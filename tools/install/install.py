from __future__ import annotations

import argparse
import contextlib
import datetime
import hashlib
import importlib.util
import json
import os
import platform
import shutil
import stat
import subprocess
import sys
import uuid
from pathlib import Path
from xml.etree import ElementTree
from xml.parsers import expat


MODS = ("FlyBrainTrauma",)
LEGACY = "FlyBrainOverlay"
DIRECTORIES = (*MODS, LEGACY)
CONFIG = "config_player.xml"
TARGETS = {
    "windows-x64-cpu": ("windows", "Windows", "win-x64", "fbt.dll", "cpu"),
    "windows-x64-hip": ("windows", "Windows", "win-x64", "fbt.dll", "hip"),
    "macos-x64": ("mac", "Mac", "osx-x64", "libfbt.dylib", "cpu"),
    "macos-arm64": ("mac-arm64", "Mac", "osx-arm64", "libfbt.dylib", "cpu"),
    "linux-x64-cpu": ("linux", "Linux", "linux-x64", "libfbt.so", "cpu"),
    "linux-x64-hip": ("linux", "Linux", "linux-x64", "libfbt.so", "hip"),
}
HELPER = "fbt_helper"
STORE = ".FlyBrainTrauma"
HEX = frozenset("0123456789abcdef")


class InstallError(Exception):
    pass


def sha256(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_name(name: str) -> None:
    if not name or name in (".", "..") or name.endswith((" ", ".")) or any(
        ord(c) < 32 or c in '<>:"/\\|?*' for c in name
    ):
        raise InstallError(f"Unsafe filename {name!r}")
    base = name.partition(".")[0].casefold()
    if base in ("con", "prn", "aux", "nul") or (
        len(base) == 4 and base[:3] in ("com", "lpt") and base[-1] in "123456789"
    ):
        raise InstallError(f"Reserved filename {name!r}")


def plain(path: Path, directory: bool = True, optional: bool = False) -> bool:
    try:
        info = path.lstat()
    except FileNotFoundError:
        if optional:
            return False
        raise InstallError(f"Missing {path}") from None
    if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise InstallError(f"Refusing a link or reparse point at {path}")
    if not (stat.S_ISDIR if directory else stat.S_ISREG)(info.st_mode):
        raise InstallError(f"Expected a regular {'directory' if directory else 'file'} at {path}")
    return True


def hashes(root: Path, package: bool = False) -> dict[str, str]:
    plain(root)
    result = {}

    def walk(folder):
        seen = set()
        for path in folder.iterdir():
            check_name(path.name)
            key = path.name.casefold()
            if key in seen:
                raise InstallError(f"Case-insensitive filename collision at {path}")
            seen.add(key)
            if path.is_dir():
                plain(path)
                walk(path)
            else:
                plain(path, directory=False)
                name = path.relative_to(root).as_posix()
                if not (package and name == "SHA256SUMS"):
                    result[name] = sha256(path)

    walk(root)
    return result


def compare(actual: dict, expected: dict, source: Path) -> None:
    if actual != expected:
        for name in sorted(set(expected) | set(actual)):
            if name not in actual:
                raise InstallError(f"Missing file {source / name}")
            if name not in expected:
                raise InstallError(f"Unlisted file {source / name}")
            if actual[name] != expected[name]:
                raise InstallError(f"Checksum mismatch for {source / name}")


def valid_backend(target: str, backend: str) -> bool:
    return target in TARGETS and (backend == TARGETS[target][-1] or (target.startswith("macos-") and backend == "metal"))


def valid_revision(revision, local=False) -> bool:
    if local is True and revision == "uncommitted":
        return True

    return isinstance(revision, str) and len(revision) == 64 and HEX.issuperset(revision) and revision != "0" * 64


def read_package(root: Path) -> tuple[dict, dict]:
    manifest = root / "SHA256SUMS"
    plain(manifest, directory=False)
    expected = {}
    for line in manifest.read_text(encoding="utf-8").splitlines():
        digest, _, name = line.partition("  ")
        if len(digest) != 64 or not HEX.issuperset(digest) or not name:
            raise InstallError(f"Malformed checksum line in {manifest}")
        for part in name.split("/"):
            check_name(part)
        if name in expected or name == "SHA256SUMS":
            raise InstallError(f"Invalid or duplicate checksum entry {name}")
        expected[name] = digest
    compare(hashes(root, package=True), expected, root)
    for name in ("build.json", "game_runtime.py", "install.py"):
        if name not in expected:
            raise InstallError(f"Missing package file {name}")
    build = json.loads((root / "build.json").read_text(encoding="utf-8"))
    if not isinstance(build, dict) or not all(isinstance(build.get(key), str) for key in
                                              ("target", "version", "game_version", "backend")):
        raise InstallError("Incomplete build.json")
    if not valid_revision(build.get("revision"), build.get("local")):
        raise InstallError("Expected a full SHA-256 commit ID in build.json")
    if build["target"] not in TARGETS:
        raise InstallError(f"Unknown package target {build['target']}")
    numbers = build["game_version"].split(".")
    if len(numbers) != 4 or not all(part.isascii() and part.isdecimal() for part in numbers):
        raise InstallError("Invalid game version in build.json")
    version = build["version"]
    if not version or not version[0].isdigit() or not version.isascii() or any(
        not c.isalnum() and c not in ".+_-" for c in version
    ):
        raise InstallError("Invalid release version in build.json")
    if not valid_backend(build["target"], build["backend"]):
        raise InstallError("The backend in build.json does not match the package target")
    return build, expected


def runtime_module(root: Path):
    sys.dont_write_bytecode = True
    spec = importlib.util.spec_from_file_location("game_runtime", root / "game_runtime.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def mod_version(version: str) -> str:
    main = "-main." in version
    base, marker, revision = version.partition("-main." if main else "+rev.")
    if not marker:
        return version

    offset = 32768 if main else 0
    if ("+rev." in base or not revision.isascii() or not revision.isdecimal()
            or revision.startswith("0") or offset + int(revision) > 65534):
        raise ValueError("Invalid mod revision")

    return f"{base}.{offset + int(revision)}"


def verify_layout(root: Path, build: dict, runtime) -> None:
    if any(path.name.casefold() == LEGACY.casefold() for path in root.iterdir()):
        raise InstallError(f"Obsolete {LEGACY} package. Extract FlyBrainTrauma to a clean folder.")
    system, folder, rid, library, _ = TARGETS[build["target"]]
    mod = root / MODS[0]
    server = mod / folder / "Server"
    native = server / "runtimes" / rid / "native" / library
    for path in (native, server / "FlyBrainTrauma.Core.dll", server / "FlyBrainTrauma.deps.json",
                 mod / "Data/malecns-v1.0.fbg"):
        plain(path, directory=False)
    package = ElementTree.parse(mod / "filelist.xml").getroot()
    if (package.tag.casefold() != "contentpackage" or package.get("name") != MODS[0]
            or package.get("modversion") != mod_version(build["version"])):
        raise InstallError(f"Unexpected package name or version in {mod / 'filelist.xml'}")
    assemblies = ElementTree.parse(mod / "PluginInfo.xml").findall(f"MainAssemblyInfo[@platforms='{folder}']")
    for side, dll in (("Server", "FlyBrainTrauma.dll"), ("Client", "FlyBrainTrauma.Client.dll")):
        relative = f"{folder}/{side}/{dll}"
        plain(mod / relative, directory=False)
        entries = [a.get("assemblypath") for a in assemblies if a.get("targets") == side]
        if len(assemblies) != 2 or entries != [f"%ModDir%/{relative}"]:
            raise InstallError(f"Expected one {relative} entry in {mod / 'PluginInfo.xml'}")
    try:
        runtime.check_native(native, system)
        if system == "mac":
            plain(native.with_name(HELPER), directory=False)
            runtime.check_native(native.with_name(HELPER), "mac-arm64", library=False)
    except runtime.GameError as error:
        raise InstallError(str(error)) from error


def vdf_tokens(path: Path):
    content = path.read_text(encoding="utf-8-sig")
    i = 0
    while i < len(content):
        if content[i].isspace():
            i += 1
        elif content.startswith("//", i):
            i = content.find("\n", i)
            if i == -1:
                return
        elif content[i] in "{}":
            yield content[i]
            i += 1
        elif content[i] == '"':
            i += 1
            value = []
            while i < len(content) and content[i] != '"':
                if content[i] == "\\" and i + 1 < len(content) and content[i + 1] in ('\\', '"'):
                    i += 1
                value.append(content[i])
                i += 1
            if i == len(content):
                raise InstallError(f"Unterminated string in {path}")
            yield '"' + "".join(value) + '"'
            i += 1
        else:
            start = i
            while i < len(content) and not content[i].isspace() and content[i] not in '{}"':
                i += 1
            yield content[start:i]


def read_vdf(path: Path) -> dict:
    root = {}
    stack = [root]
    key = None
    for word in vdf_tokens(path):
        if word == "{":
            if key is None:
                raise InstallError(f"Unexpected opening brace in {path}")
            stack[-1][key] = {}
            stack.append(stack[-1][key])
            key = None
        elif word == "}":
            if len(stack) == 1 or key is not None:
                raise InstallError(f"Unexpected closing brace in {path}")
            stack.pop()
        else:
            value = word[1:-1] if word.startswith('"') else word
            if key is None:
                key = value.casefold()
            else:
                stack[-1][key] = value
                key = None
    if len(stack) != 1 or key is not None:
        raise InstallError(f"Incomplete Steam metadata at {path}")
    return root


def steam_roots():
    home = Path.home()
    for key in ("STEAM_COMPAT_CLIENT_INSTALL_PATH", "STEAM_ROOT"):
        if os.environ.get(key):
            yield Path(os.environ[key])
    if sys.platform == "win32":
        import winreg

        for hive, key, name in (
            (winreg.HKEY_CURRENT_USER, r"SOFTWARE\Valve\Steam", "SteamPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
        ):
            with contextlib.suppress(OSError):
                with winreg.OpenKey(hive, key) as handle:
                    yield Path(winreg.QueryValueEx(handle, name)[0])
        for key in ("ProgramFiles(x86)", "ProgramFiles"):
            if os.environ.get(key):
                yield Path(os.environ[key]) / "Steam"
    elif sys.platform == "darwin":
        yield home / "Library/Application Support/Steam"
    else:
        yield home / ".steam/root"
        yield home / ".steam/steam"
        yield Path(os.environ.get("XDG_DATA_HOME", home / ".local/share")) / "Steam"
        yield home / ".var/app/com.valvesoftware.Steam/.local/share/Steam"
        yield home / ".var/app/com.valvesoftware.Steam/.steam/steam"


def libraries(roots):
    for root in roots:
        root = root.expanduser()
        if root.name.casefold() == "steamapps":
            root = root.parent
        yield root / "steamapps"
        for path in (root / "steamapps/libraryfolders.vdf", root / "config/libraryfolders.vdf"):
            if not path.is_file():
                continue
            folders = read_vdf(path).get("libraryfolders")
            if not isinstance(folders, dict):
                raise InstallError(f"Missing libraryfolders section in {path}")
            for key, item in folders.items():
                if key.isdecimal():
                    location = item.get("path") if isinstance(item, dict) else item
                    if isinstance(location, str) and Path(location).is_absolute():
                        yield Path(location) / "steamapps"


def game_folders(steamapps: Path):
    common = steamapps / "common"
    for title in ("Barotrauma", "Barotrauma Dedicated Server", "Barotrauma DedicatedServer"):
        yield common / title
    for file in steamapps.glob("appmanifest_*.acf"):
        try:
            app = read_vdf(file).get("appstate")
        except (InstallError, OSError, UnicodeError):
            continue
        if not isinstance(app, dict) or "barotrauma" not in str(app.get("name", "")).casefold():
            continue
        directory = app.get("installdir")
        if isinstance(directory, str):
            check_name(directory)
            yield common / directory


def same_folder(first, second) -> bool:
    try:
        return os.path.samefile(first, second)
    except (OSError, ValueError):
        return False


def within(path: Path, folder: Path) -> bool:
    return any(same_folder(parent, folder) for parent in (path, *path.parents))


def game_path(path: Path) -> Path:
    path = path.expanduser().resolve()
    if path.is_file() and path.name.casefold() in {
        "barotrauma", "barotrauma.exe", "dedicatedserver", "dedicatedserver.exe", "dedicatedserver.dll"
    }:
        path = path.parent
    for folder in (path, path / "Contents/MacOS", path / "Barotrauma.app/Contents/MacOS"):
        if (folder / "DedicatedServer.dll").is_file():
            return folder.resolve()
    raise InstallError(f"No DedicatedServer.dll under {path}")


def discover(options, runtime, system: str) -> tuple[Path, bool]:
    if options.game_dir or options.server_dir:
        return game_path(options.game_dir or options.server_dir), bool(options.server_dir or options.server_only)
    roots = options.steam_root or steam_roots()
    matches = {}
    rejected = []
    for folder in dict.fromkeys(p.resolve() for p in libraries(roots)):
        for candidate in dict.fromkeys(game_folders(folder)):
            try:
                game = game_path(candidate)
            except InstallError:
                continue
            dedicated = not any((game / name).is_file() for name in (
                "Barotrauma", "Barotrauma.exe", "Barotrauma.dll", "Barotrauma.deps.json", "Barotrauma.runtimeconfig.json"
            ))
            try:
                found = runtime.detect_platform(game)
            except runtime.GameError as error:
                rejected.append(f"{game} ({error})")
                continue
            if found != system:
                rejected.append(f"{game} ({found})")
            elif not any(same_folder(game, known) for known in matches):
                matches[game] = dedicated
    if not matches:
        detected = "\nOther installations:\n" + "\n".join(rejected) if rejected else ""
        raise InstallError(f"No matching Steam installation. Use --game-dir or --server-dir.{detected}")
    if options.server_only and any(matches.values()):
        matches = {path: True for path, server in matches.items() if server}
    if len(matches) != 1:
        raise InstallError("Multiple installations. Select --game-dir or --server-dir:\n" + "\n".join(map(str, matches)))
    game, dedicated = next(iter(matches.items()))
    return game, dedicated or options.server_only


def supported_macos(release: str) -> bool:
    parts = release.split(".")
    return all(part.isascii() and part.isdecimal() for part in parts) and int(parts[0]) >= 27


def check_host(target: str, options) -> bool:
    host = {"darwin": "macos", "win32": "windows", "linux": "linux"}.get(sys.platform)
    machine = platform.machine().casefold()
    arm = machine in ("arm64", "aarch64")
    if host == "macos" and not arm:
        probe = subprocess.run(["/usr/sbin/sysctl", "-n", "hw.optional.arm64"], capture_output=True, text=True)
        arm = probe.stdout.strip() == "1"
    proton = host == "linux" and target.startswith("windows-")
    if proton and (target != "windows-x64-cpu" or options.native):
        raise InstallError("For Proton use windows-x64-cpu. For native Linux use a linux-x64 package.")
    if options.proton and not proton:
        raise InstallError("--proton requires Linux and the windows-x64-cpu package")
    if not proton and (host is None or not target.startswith(host + "-")):
        raise InstallError(f"Package {target} does not match host {sys.platform}")
    if target == "macos-arm64" and not arm:
        raise InstallError("The arm64 package requires an Apple silicon Mac and an arm64 game")
    if machine not in ("x86_64", "amd64", "x64") and not (host == "macos" and arm):
        raise InstallError(f"Unsupported host architecture {machine} for {target}")
    if host == "macos" and not (options.recover or options.list_backups or options.rollback is not None):
        release = platform.mac_ver()[0]
        if not supported_macos(release):
            raise InstallError(f"FlyBrainTrauma requires macOS 27 or newer. Detected version {release or 'unknown'}.")
        print(f"macOS {release}")
    print(f"Host {host} {machine}" + (" running Windows Barotrauma under Proton" if proton else ""))
    if target == "macos-x64" and arm:
        print("Use Rosetta for the x64 game on Apple silicon.")
    return proton


def backend_info(build: dict) -> None:
    requested = os.environ.get("FBT_BACKEND", "").strip().casefold() or "auto"
    print(f"Package backend {build['backend']}. Launch setting FBT_BACKEND={requested}. Mod Settings take priority.")

    if requested not in ("cpu", "hip", "cuda", "auto", "metal"):
        print("Set FBT_BACKEND to cpu, auto, metal, cuda or hip before starting the host.")

    if build["backend"] == "cpu":
        print("This package is CPU only. Auto selects the CPU.")
        return

    included = ("hip", "cuda") if build["backend"] == "hip" else (build["backend"],)
    if requested in ("hip", "cuda", "metal") and requested not in included:
        print(f"This package does not include {requested}. Set FBT_BACKEND=cpu or FBT_BACKEND=auto.")
    device = "Metal 4" if build["backend"] == "metal" else "HIP or CUDA"
    print(f"Set FBT_BACKEND=auto to try {device} with CPU fallback, FBT_BACKEND={' or '.join(included)} to request {device}, "
          "or FBT_BACKEND=cpu to use CPU. Confirm the selected device and backend with fbt backend.")
    if build["backend"] == "metal":
        return
    if sys.platform == "win32":
        sdk = Path(os.environ.get("HIP_PATH", ""))
        paths = [sdk / "bin/amdhip64_6.dll"] if sdk.is_absolute() else []
        paths.append(Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32/amdhip64_6.dll")
    else:
        roots = (Path(os.environ.get(key, "")) for key in ("HIP_PATH", "ROCM_PATH"))
        paths = [sdk / "lib/libamdhip64.so.6" for sdk in roots if sdk.is_absolute()]
        paths.extend(Path(p) / "libamdhip64.so.6" for p in os.environ.get("LD_LIBRARY_PATH", "").split(":") if p)
        paths.append(Path("/opt/rocm/lib/libamdhip64.so.6"))
    runtime = next((p for p in paths if p.is_file()), None)
    print(f"HIP runtime found at {runtime}" if runtime else "HIP 6 runtime not found in standard locations.")
    print("CUDA needs an NVIDIA Pascal or newer GPU and its normal driver.")


def process_name(value: str) -> str:
    return value.strip().strip('"').replace("\\", "/").rsplit("/", 1)[-1].casefold()


def has_game_process(names, commands) -> bool:
    executables = {"barotrauma", "barotrauma.exe", "dedicatedserver", "dedicatedserver.exe"}
    if any(process_name(name) in executables for name in names):
        return True
    for command in commands:
        words = command.split()
        if not words:
            continue
        host = process_name(words[0])
        if host in executables:
            return True
        if host in ("dotnet", "dotnet.exe", "wine", "wine64", "wine-preloader", "wine64-preloader", "proton"):
            if any(process_name(word) in ("barotrauma.dll", "dedicatedserver.dll", "barotrauma.exe", "dedicatedserver.exe")
                   for word in words[1:]):
                return True
    return False


def check_idle() -> None:
    def query(args):
        return subprocess.check_output(args, text=True, errors="replace", timeout=20).splitlines()

    try:
        if sys.platform == "win32":
            shell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
            query_text = (
                "$ErrorActionPreference='Stop'\n"
                "Get-CimInstance Win32_Process | ForEach-Object {\n"
                "  $_.Name\n"
                "  if ($_.Name -eq 'dotnet.exe') { 'dotnet ' + $_.CommandLine }\n"
                "}"
            )
            names = commands = query([str(shell), "-NoProfile", "-NonInteractive", "-Command", query_text])
        else:
            names = query(["ps", "-ax", "-o", "comm="])
            commands = query(["ps", "-axww", "-o", "args="])
    except (KeyError, OSError, subprocess.SubprocessError) as error:
        raise InstallError(f"Cannot check running processes ({error})") from error
    if not names or not commands:
        raise InstallError("Cannot read the process list")
    if has_game_process(names, commands):
        raise InstallError("Close Barotrauma and DedicatedServer before installing or restoring packages.")


def user_file(relative: str) -> bool:
    path = Path(relative.casefold())
    folders = path.parts[:-1]
    if folders and folders[0] == "overlay":
        folders = folders[1:]
    if folders and folders[0] == "data":
        folders = folders[1:]
    if folders and folders[0] in ("brains", "memory"):
        return path.suffix in (".fbt", ".generation", ".removed", ".pending", ".csv")
    if folders and folders[0] in ("saves", "campaigns"):
        return path.suffix in (".save", ".sav", ".xml", ".json")
    if path.suffix not in (".json", ".ini", ".cfg", ".toml", ".xml", ".yaml", ".yml"):
        return False
    if folders:
        return folders[0] in ("config", "settings", "preferences")
    return path.stem in ("config", "settings", "preferences", "regions", "user", "flybraintrauma", "flybrainoverlay")


def package_spans(xml: bytes):
    parser = expat.ParserCreate()
    parents = []
    active = []
    group = ["config", "contentpackages", "regularpackages"]
    insertion = None
    package = None

    def start(tag, attributes):
        nonlocal package
        if parents == group and tag.casefold() == "package":
            path = attributes.get("path", "").replace("\\", "/").removeprefix("./").casefold()
            for name in DIRECTORIES:
                if path == f"LocalMods/{name}/filelist.xml".casefold():
                    package = name, parser.CurrentByteIndex
        parents.append(tag.casefold())

    def end(tag):
        nonlocal package, insertion
        index = parser.CurrentByteIndex
        if parents == group:
            insertion = index, tag
        parents.pop()
        if package and parents == group:
            name, first = package
            if xml.startswith(b"</" + tag.encode(), index):
                index = xml.index(b">", index) + 1
            comment = b"<!--" + name.encode() + b"-->"
            prefix = xml[:first].rstrip()
            if prefix.endswith(comment):
                first = len(prefix) - len(comment)
            active.append((name, len(xml[:first].rstrip()), index))
            package = None

    parser.StartElementHandler = start
    parser.EndElementHandler = end
    try:
        if b"\x00" in xml or b"<!DOCTYPE" in xml:
            raise InstallError(f"Unsupported encoding or doctype in {CONFIG}")
        parser.Parse(xml, True)
    except (expat.ExpatError, LookupError) as error:
        raise InstallError(f"Cannot read {CONFIG} ({error})") from error
    return active, insertion


def migrate_config(current: bytes, desired: dict, previous: bytes | None, baseline: dict) -> bytes:
    active, insertion = package_spans(current)
    if not insertion:
        return current
    present = {name for name, _, _ in active if desired[name] is not None}
    if previous is not None:
        original, _ = package_spans(previous)
        if (hashlib.sha256(current).hexdigest() == baseline[CONFIG][CONFIG]
                and all(desired[name] is not None for name, _, _ in original)):
            return previous
        restore = {name for name, _, _ in original if name not in present and desired[name] is not None
                   and baseline[name] is None}
        if any(name not in present and baseline[name] is not None for name, _, _ in original):
            restore.clear()
        if restore:
            index, tag = insertion
            extra = b"".join(previous[first:last] for name, first, last in original if name in restore)
            if current.startswith(b"</" + tag.encode(), index):
                current = current[:index] + extra + current[index:]
            else:
                current = current[:index - 2] + b">" + extra + f"</{tag}>".encode() + current[index:]
    for name, first, last in reversed(active):
        if desired[name] is None:
            current = current[:first] + current[last:]
    return current


def location(folder: Path, name: str, live: bool) -> Path:
    return (folder.parent if live and name == CONFIG else folder) / name


def snapshot(folder: Path, names=MODS, *, live=False) -> dict:
    files = {}
    for name in names:
        path = location(folder, name, live)
        if name == CONFIG:
            files[name] = {name: sha256(path)} if plain(path, directory=False, optional=True) else None
        else:
            files[name] = hashes(path) if plain(path, optional=True) else None
    return files


def verify_snapshot(folder: Path, expected: dict, *, live=False) -> None:
    for name, actual in snapshot(folder, expected, live=live).items():
        wanted = expected[name]
        if (wanted is None) != (actual is None):
            raise InstallError(f"Unexpected presence or absence of {folder / name}")
        if actual is not None:
            compare(actual, wanted, folder / name)


def check_installation(mods: Path) -> dict:
    if plain(mods, optional=True):
        for child in mods.iterdir():
            if child.name.casefold() in (n.casefold() for n in DIRECTORIES) and child.name not in DIRECTORIES:
                raise InstallError(f"Unexpected capitalization at {child}")
    current = snapshot(mods, DIRECTORIES)
    for name, files in current.items():
        if files is not None:
            manifest = mods / name / "filelist.xml"
            package = ElementTree.parse(manifest).getroot() if "filelist.xml" in files else None
            if package is None or package.tag.casefold() != "contentpackage" or package.get("name") != name:
                raise InstallError(f"Unrecognized existing mod directory {mods / name}")
    return current


def backup_id() -> str:
    moment = datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    return f"{moment}-{uuid.uuid4().hex[:12]}"


def valid_id(name: str) -> bool:
    stamp, _, suffix = name.partition("-")
    return (len(stamp) == 22 and stamp[8] == "T" and stamp.endswith("Z")
            and stamp[:8].isdigit() and stamp[9:-1].isdigit()
            and len(suffix) == 12 and HEX.issuperset(suffix))


def backups(store: Path, receipt: str) -> list[Path]:
    matches = []
    if plain(store, optional=True):
        for path in store.iterdir():
            if valid_id(path.name) and plain(path) and plain(path / receipt, directory=False, optional=True):
                matches.append(path)
    return sorted(matches, reverse=True)


@contextlib.contextmanager
def locked(store: Path):
    if not plain(store, optional=True):
        store.mkdir(exist_ok=True)
        plain(store)
    path = store / "installer.lock"
    plain(path, directory=False, optional=True)
    with path.open("a+b") as handle:
        try:
            if sys.platform == "win32":
                import msvcrt

                handle.seek(0)
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl

                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as error:
            raise InstallError("Another installer may be using this game folder") from error
        yield


def read_receipt(transaction: Path, game: Path, pending: bool = False) -> dict:
    path = transaction / ("pending.json" if pending else "complete.json")
    plain(path, directory=False)
    receipt = json.loads(path.read_text(encoding="utf-8"))
    if (not isinstance(receipt, dict) or not isinstance(receipt.get("action"), str)
            or receipt.get("format") != 1 or receipt.get("id") != transaction.name
            or not isinstance(receipt.get("game"), str) or not same_folder(receipt["game"], game)):
        raise InstallError(f"Invalid or unrelated backup record {path}")
    for key in ("before", "after"):
        files = receipt.get(key)
        if not isinstance(files, dict) or files.keys() not in (set(DIRECTORIES), {*DIRECTORIES, CONFIG}):
            raise InstallError(f"Malformed backup record {path}")
        if CONFIG in files and (not isinstance(files[CONFIG], dict) or files[CONFIG].keys() != {CONFIG}):
            raise InstallError(f"Malformed configuration record {path}")
        for entries in files.values():
            if entries is None:
                continue
            if not isinstance(entries, dict):
                raise InstallError(f"Malformed file list in {path}")
            for name, digest in entries.items():
                for part in name.split("/"):
                    check_name(part)
                if not isinstance(digest, str) or len(digest) != 64 or not HEX.issuperset(digest):
                    raise InstallError(f"Malformed digest in {path}")
    if receipt["before"].keys() != receipt["after"].keys():
        raise InstallError(f"Inconsistent backup record {path}")
    plain(transaction / "previous")
    plain(transaction / "incoming")
    return receipt


def move(source: Path, destination: Path) -> None:
    if os.path.lexists(destination):
        raise InstallError(f"Refusing to overwrite {destination}")
    source.rename(destination)


def recover(transaction: Path, game: Path, dry: bool) -> None:
    receipt = read_receipt(transaction, game, pending=True)
    mods = game / "LocalMods"
    plain(mods)
    incoming = transaction / "incoming"
    previous = transaction / "previous"
    names = receipt["before"]
    old, new, live = snapshot(previous, names), snapshot(incoming, names), snapshot(mods, names, live=True)
    moves = []
    for name in reversed(names):
        before, after = receipt["before"][name], receipt["after"][name]
        target = location(mods, name, live=True)
        if old[name] is None and live[name] == before and new[name] == after:
            continue
        if old[name] != before:
            raise InstallError(f"Original files are missing or changed for {name}. Inspect {transaction}.")
        if new[name] is None and live[name] == after and after is not None:
            moves.append((target, incoming / name))
        elif live[name] is not None or new[name] != after:
            raise InstallError(f"Files changed during interruption for {name}. Inspect {transaction}.")
        if before is not None:
            moves.append((previous / name, target))
    if dry:
        print(f"Would recover interrupted transaction {transaction.name} with {len(moves)} moves.")
        return
    check_idle()
    for source, destination in moves:
        move(source, destination)
    verify_snapshot(mods, receipt["before"], live=True)
    move(transaction / "pending.json", transaction / "recovered.json")
    print(f"Restored the original installation for transaction {transaction.name}.")


def copy_verified(source: Path, path: Path, digest: str) -> None:
    plain(source, directory=False)
    path.parent.mkdir(parents=True, exist_ok=True)
    if os.path.lexists(path):
        raise InstallError(f"File collision at {path}")
    shutil.copy2(source, path)
    if sha256(path) != digest:
        raise InstallError(f"Source changed while staging {source}")


def apply(game: Path, source: Path, before: dict, desired: dict, label: str, dry: bool, baseline: dict) -> None:
    mods = game / "LocalMods"
    keep = {}
    after = {name: None if desired[name] is None else desired[name].copy() for name in DIRECTORIES}
    for name in DIRECTORIES:
        installed = baseline.get(name) or {}
        for key, digest in (before[name] or {}).items():
            if not user_file(key):
                continue
            target, relative = name, key
            if name == LEGACY and after[LEGACY] is None:
                target, relative = MODS[0], "Overlay/" + key
            elif name == MODS[0] and key.startswith("Overlay/") and after[LEGACY] is not None:
                target, relative = LEGACY, key.removeprefix("Overlay/")
            if after[target] is None or (relative not in desired[target] and installed.get(key) == digest):
                continue
            if (target, relative) in keep:
                raise InstallError(f"Conflicting user settings at {target}/{relative}")
            keep[target, relative] = mods / name / key
            after[target][relative] = digest
    if keep:
        print(f"Preserving {len(keep)} user files.")
    config = game / CONFIG
    if plain(config, directory=False, optional=True):
        current = config.read_bytes()
        prior = (source / CONFIG).read_bytes() if CONFIG in desired else None
        updated = migrate_config(current, desired, prior, baseline)
        if updated != current:
            package_spans(updated)
            before[CONFIG] = {CONFIG: hashlib.sha256(current).hexdigest()}
            after[CONFIG] = {CONFIG: hashlib.sha256(updated).hexdigest()}
            print(f"Updating local FlyBrainTrauma package references in {CONFIG}.")
    if before == after:
        print("LocalMods already matches the requested installation.")
        return
    if dry:
        print(f"Would {label} in {mods}. Backups go in {game / STORE}.")
        return
    transaction = game / STORE / backup_id()
    transaction.mkdir()
    incoming = transaction / "incoming"
    previous = transaction / "previous"
    incoming.mkdir()
    previous.mkdir()
    for name, files in after.items():
        if files is None:
            continue
        if name == CONFIG:
            with (incoming / name).open("xb") as handle:
                handle.write(updated)
                handle.flush()
                os.fsync(handle.fileno())
            shutil.copymode(config, incoming / name)
            continue
        (incoming / name).mkdir()
        for relative, digest in files.items():
            origin = keep.get((name, relative), source / name / relative)
            copy_verified(origin, incoming / name / relative, digest)
    verify_snapshot(incoming, after)
    verify_snapshot(mods, before, live=True)
    check_idle()
    mods.mkdir(exist_ok=True)
    plain(mods)
    plan = {"id": transaction.name, "format": 1, "game": str(game), "action": label, "before": before, "after": after}
    temporary = transaction / "plan.tmp"
    with temporary.open("x", encoding="utf-8") as handle:
        json.dump(plan, handle, indent=2, sort_keys=True)
        handle.flush()
        os.fsync(handle.fileno())
    pending = transaction / "pending.json"
    move(temporary, pending)
    try:
        for name in after:
            check_idle()
            target = location(mods, name, live=True)
            if before[name] is not None:
                move(target, previous / name)
            if after[name] is not None:
                move(incoming / name, target)
        verify_snapshot(previous, before)
        verify_snapshot(mods, after, live=True)
        move(pending, transaction / "complete.json")
    except BaseException as error:
        try:
            recover(transaction, game, dry=False)
        except BaseException as recovery:
            raise InstallError(
                f"Switch interrupted ({error}). Recovery could not finish ({recovery}). "
                f"Close the game and rerun with --recover. Keep {transaction}."
            ) from recovery
        raise
    print(f"Verified {mods}. Previous files are in {previous}.")
    print(f"To undo this change, run the installer with --rollback {transaction.name}.")


def switch(game: Path, root: Path, build: dict, expected: dict, options) -> None:
    store = game / STORE
    mods = game / "LocalMods"
    if within(game, root) or within(root, mods) or within(root, store):
        raise InstallError("Extract the package outside LocalMods and installer backups.")
    plain(store, optional=True)
    plain(mods, optional=True)
    if options.list_backups:
        available = backups(store, "complete.json")
        if not available:
            print(f"No installation backups in {store}.")
        for path in available:
            receipt = read_receipt(path, game)
            print(f"{path.name}  before {receipt['action']}")
        return
    check_idle()
    with contextlib.nullcontext() if options.dry_run else locked(store):
        pending = backups(store, "pending.json")
        if options.recover:
            if not pending:
                print("No interrupted transaction requires recovery.")
                return
            if len(pending) != 1:
                raise InstallError(f"Multiple interrupted transactions. Inspect {store}.")
            recover(pending[0], game, options.dry_run)
            return
        if pending:
            raise InstallError(f"Interrupted installation in {pending[0]}. Run with --recover first.")
        before = check_installation(mods)
        baseline = {}
        if options.rollback is not None:
            available = backups(store, "complete.json")
            if options.rollback:
                available = [path for path in available if path.name == options.rollback]
            if not available:
                raise InstallError(f"No matching backup in {store}")
            prior = available[0]
            receipt = read_receipt(prior, game)
            source = prior / "previous"
            desired = receipt["before"]
            baseline = receipt["after"]
            verify_snapshot(source, desired)
            label = f"restore backup {prior.name}"
        else:
            source = root
            desired = {name: {path[len(name) + 1:]: digest for path, digest in expected.items()
                              if path.startswith(name + "/")} for name in MODS}
            desired[LEGACY] = None
            label = f"install {build['version']} ({build['target']})"
        apply(game, source, before, desired, label, options.dry_run, baseline)


def arguments(argv):
    parser = argparse.ArgumentParser(description="Install FlyBrainTrauma in a closed Barotrauma installation.",
                                     allow_abbrev=False)
    locations = parser.add_mutually_exclusive_group()
    locations.add_argument("--game-dir", type=Path, help="Game directory, Mac app bundle or executable")
    locations.add_argument("--server-dir", type=Path, help="Dedicated server directory or executable")
    locations.add_argument("--steam-root", type=Path, action="append", help="Steam or library root, repeat to search several")
    parser.add_argument("--server-only", action="store_true", help="Check only the dedicated server runtime")
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--proton", action="store_true", help="Require Windows x64 CPU Barotrauma on Linux")
    modes.add_argument("--native", action="store_true", help="Require the native game on this host")
    parser.add_argument("--dry-run", action="store_true", help="Check and report without writing files")
    actions = parser.add_mutually_exclusive_group()
    actions.add_argument("--rollback", nargs="?", const="", metavar="ID", help="Restore the latest backup or a specific ID")
    actions.add_argument("--list-backups", action="store_true", help="List backup IDs and actions")
    actions.add_argument("--recover", action="store_true", help="Restore directories after an interrupted switch")
    actions.add_argument("--verify-only", action="store_true", help="Verify the extracted package without locating Barotrauma")
    return parser.parse_args(argv)


def run(root: Path, options) -> None:
    build, expected = read_package(root)
    runtime = runtime_module(root)
    verify_layout(root, build, runtime)
    print(f"Verified {len(expected)} files for FlyBrainTrauma {build['version']} ({build['target']}).")
    if options.verify_only:
        return
    check_host(build["target"], options)
    system = TARGETS[build["target"]][0]
    game, dedicated = discover(options, runtime, system)
    try:
        info = runtime.verify(game, system, build["game_version"], server_only=dedicated)
    except runtime.GameError as error:
        raise InstallError(f"{game}: {error}") from error
    kind = "Dedicated server" if dedicated else "Barotrauma"
    print(f"{kind} {info['version']} ({info['rid']}) in {game}")
    backend_info(build)
    if options.dry_run:
        print("Dry run. No files will be changed.")
    switch(game, root, build, expected, options)
    if not (options.dry_run or options.recover or options.list_backups or options.rollback is not None):
        if not dedicated:
            print("Enable FlyBrainTrauma in Barotrauma if needed.")


def main() -> int:
    if sys.version_info < (3, 11):
        print("Python 3.11 or newer is required.", file=sys.stderr)
        return 2
    try:
        run(Path(__file__).resolve().parent, arguments(sys.argv[1:]))
    except (InstallError, OSError, ValueError, ElementTree.ParseError, subprocess.SubprocessError) as error:
        print(f"FlyBrainTrauma: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
