import argparse
import gzip
import hashlib
import io
import json
import os
import stat
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path
from xml.etree import ElementTree


ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "tools" / name) for name in ("ci", "install", "scripts")]

import bootstrap
import check_exports
import game_runtime
import install
from test_game_runtime import make_game


COMMON = {"CCMath.txt", "Reference.txt", "CC-BY-4.0.txt"}
HIP = {"ROCm-HIP.txt", "ROCm-CLR.txt", "hipBLAS.txt", "hipBLAS-common.txt"}
METAL = {"Metal-CPP.txt"}
MAC = {"Azoth-Engine.txt", "corsix-amx.txt"}
WINDOWS = {"LLVM.txt"}
LINUX = {"GCC-Runtime.txt"}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def hexadecimal(value, length):
    return isinstance(value, str) and len(value) == length and install.HEX.issuperset(value)


def require_revision(revision, local=False):
    require(install.valid_revision(revision, local), "Expected a full SHA-256 commit ID")


def metadata(source: Path, version: str, revision: str, local: bool, *, skip_tests=False) -> dict:
    require_revision(revision, local)
    project = ElementTree.parse(ROOT / "plugin/Server/FlyBrainTrauma.csproj")
    require(project.findtext(".//Version") == install.mod_version(version), "Version differs from the plugin project")
    game = project.find(".//AssemblyMetadata[@Include='GameVersion']").get("Value")
    install.plain(source)
    install.plain(source / "evidence.json", directory=False)
    evidence = json.loads((source / "evidence.json").read_text(encoding="utf-8"))
    fields = {"target", "platform", "game", "graph_sha256", "native_sha256", "symbols", "mods"}
    fields.update({"tests"} if skip_tests else {"ctest", "dotnet", "replay", "validation", "hardware"})
    require(set(evidence) - {"backend", "game_platform"} == fields, "Invalid evidence keys")

    target = evidence["target"]
    require(target in install.TARGETS, "Unknown build target")
    platform, _, _, _, default_backend = install.TARGETS[target]

    if "game_platform" in evidence:
        require(platform == "mac-arm64" and evidence["game_platform"] == "mac", "Invalid game reference platform")

    backend = evidence.get("backend", default_backend)
    require(install.valid_backend(target, backend), "Backend does not match target")
    require(evidence["platform"] == platform and evidence["mods"] is True and evidence["game"] == game,
            "Build lacks compatible game and mod evidence")
    require(evidence["graph_sha256"] == bootstrap.GRAPH_SHA256 and hexadecimal(evidence["native_sha256"], 64),
            "Invalid build digests")

    if skip_tests:
        require(evidence["tests"] == "skipped", "Expected a build with tests explicitly skipped")
    else:
        validate_tests(evidence, backend)

    return {"target": target, "version": version, "revision": revision, "local": local, "game_version": game,
            "backend": backend, "license": "GPL-3.0-only", "evidence": evidence}


def validate_tests(evidence, backend):
    require(set(evidence["dotnet"]) == {"normal", "fresh"} and all(type(count) is int and count > 0
            for count in [evidence["ctest"], *evidence["dotnet"].values()]), "Missing test results")
    replay = evidence["replay"]
    require(set(replay) == {"brains", "frames", "steps", "spikes", "commands_fnv", "state_fnv"} and
            (replay["brains"], replay["frames"], replay["steps"]) == (2, 12, 400) and
            type(replay["spikes"]) is int and replay["spikes"] > 0 and hexadecimal(replay["commands_fnv"], 16)
            and hexadecimal(replay["state_fnv"], 16), "Incomplete replay")

    hardware = evidence["hardware"]
    require(type(hardware) is bool and (not hardware or backend != "cpu"), "Invalid hardware claim")
    checks = evidence["validation"]
    fallback = {"cpu": {1}, "hip": {2, 3}, "metal": {2, 3, 4, 5}}
    expected = {"cpu": {(1, 0)}, "auto": {(1, reason) for reason in fallback[backend]}}
    if backend == "metal":
        expected["auto"].add((4, 0))

    if hardware:
        expected[backend] = {(4 if backend == "metal" else 2, 0)}

    require(checks.keys() == expected.keys(), "Missing backend validation")

    for mode, readings in checks.items():
        require(set(readings) == {"backend", "fallback", "spikes", "pairings", "dispatches"} and
                all(type(value) is int and value >= 0 for value in readings.values()) and
                (readings["backend"], readings["fallback"]) in expected[mode] and
                (readings["dispatches"] > 0) == (readings["backend"] != 1) and
                all(readings[key] == checks["cpu"][key] > 0 for key in ("spikes", "pairings")),
                f"Invalid {mode} validation")


def inspect_binary(*command):
    return subprocess.check_output(command, text=True, env=dict(os.environ, LC_ALL="C")).splitlines()


def verify_native(path: Path, platform: str, backend: str):
    game_runtime.check_native(path, platform)
    if platform == "windows":
        executable = "llvm-readobj"
        names = lambda flag: {line.strip()[6:] for line in inspect_binary(executable, flag, path)
                              if line.strip().startswith("Name: ")}
        exports = names("--coff-exports")
        libraries = {name.lower() for name in names("--coff-imports")}
        require("kernel32.dll" in libraries and all(name in {"kernel32.dll", "ucrtbase.dll"} or
                name.startswith("api-ms-win-crt-") and name.endswith(".dll") for name in libraries),
                f"Unexpected Windows runtime imports {libraries}")
    elif platform == "linux":
        exports = {line.split()[-1] for line in inspect_binary("nm", "-D", "--defined-only", path) if line.strip()}
        dynamic = inspect_binary("readelf", "-d", path)
        libraries = {line.partition("[")[2].partition("]")[0] for line in dynamic if "(NEEDED)" in line}
        require("libc.so.6" in libraries and libraries <= {"libc.so.6", "libm.so.6", "libpthread.so.0", "libdl.so.2",
                "librt.so.1", "libgcc_s.so.1", "libstdc++.so.6", "ld-linux-x86-64.so.2"} and
                not any("(RPATH)" in line or "(RUNPATH)" in line for line in dynamic),
                f"Unexpected Linux runtime imports or search path {libraries}")
    else:
        exports = check_exports.exported(path)
        libraries = {line.strip().split(" (")[0] for line in inspect_binary("otool", "-L", path)[1:]}
        required = {"@rpath/libfbt.dylib", "/usr/lib/libc++.1.dylib", "/usr/lib/libSystem.B.dylib"}
        allowed = required.copy()
        if backend == "metal":
            frameworks = ("Foundation", "Metal", "MetalPerformanceShadersGraph", "MetalPerformanceShaders",
                          "QuartzCore", "CoreFoundation")
            for framework in frameworks:
                base = f"/System/Library/Frameworks/{framework}.framework"
                allowed.update({f"{base}/{framework}", f"{base}/Versions/A/{framework}", f"{base}/Versions/C/{framework}"})
            allowed.add("/usr/lib/libobjc.A.dylib")
            require(any(path.endswith("/Metal") for path in libraries), "Missing Metal framework")
        require(required <= libraries <= allowed,
                f"Unexpected Mac runtime imports {libraries}")
        commands = inspect_binary("xcrun", "vtool", "-show-build", path)
        minimum = [line.split()[1] for line in commands if line.strip().startswith("minos ")]
        require(minimum == ["27.0"], "Expected macOS 27.0 deployment target")
        if platform == "mac":
            helper = path.with_name(install.HELPER)
            game_runtime.check_native(helper, "mac-arm64", library=False)
            inspect_binary("codesign", "--verify", "--strict", helper)

    expected = check_exports.declared(ROOT / "engine/include/fbt.h")
    require(expected and exports == expected, f"Native export mismatch {exports ^ expected}")
    image = path.read_bytes()
    if backend == "metal":
        require(all(marker in image for marker in (b"fbt_open", b"fbt_advance", b"fbt_deliver", b"fbt_settle")), "Metal kernel mismatch")
    else:
        for marker in (b"hipblasSgemm", b"gfx1030", b"fbt_advance_256", b"fbt_advance_512", b"fbt_advance_1024"):
            require((marker in image) == (backend == "hip"), "HIP kernel mismatch")
        for marker in (b"cuModuleLoadData", b".target sm_60"):
            require((marker in image) == (backend == "hip"), "CUDA kernel mismatch")


def validate_mod(mods: Path, build: dict, digests: dict) -> Path:
    platform, folder, rid, library, _ = install.TARGETS[build["target"]]
    server = f"FlyBrainTrauma/{folder}/Server"
    native = f"runtimes/{rid}/native/{library}"
    graph = "FlyBrainTrauma/Data/" + bootstrap.GRAPH.name
    client = f"FlyBrainTrauma/{folder}/Client/FlyBrainTrauma.Client.dll"
    assemblies = {f"{server}/FlyBrainTrauma.dll", f"{server}/FlyBrainTrauma.Core.dll", client}
    deps = f"{server}/FlyBrainTrauma.deps.json"
    names = assemblies | {f"{server}/{native}", graph, deps, "FlyBrainTrauma/filelist.xml", "FlyBrainTrauma/PluginInfo.xml"}
    if platform == "mac":
        names.add(f"{server}/runtimes/{rid}/native/{install.HELPER}")
    require(digests.keys() == names, "Unexpected or missing mod files")

    require(digests[graph] == bootstrap.GRAPH_SHA256 and
            digests[f"{server}/{native}"] == build["evidence"]["native_sha256"], "Evidence and packaged files differ")
    install.verify_layout(mods, build, game_runtime)
    version = install.mod_version(build["version"])
    assembly = version + ".0" if version.count(".") == 2 else version
    for name in assemblies:
        game_runtime.check_assembly(mods / name, platform, assembly)
    require(game_runtime.monogame_name(platform).encode() in (mods / client).read_bytes(), "Wrong MonoGame reference")
    dependencies = json.loads((mods / deps).read_text(encoding="utf-8"))
    target = dependencies["targets"][".NETCoreApp,Version=v8.0"]
    require(target["FlyBrainTrauma/" + version]["dependencies"]["FlyBrainTrauma.Core"] == version and
            target["FlyBrainTrauma.Core/" + version]["runtimeTargets"] == {native: {"rid": rid, "assetType": "native"}},
            "Wrong native runtime asset")
    return mods / server / native


def mod_files(source: Path, build: dict) -> dict:
    mods = source / "mods"
    digests = install.hashes(mods)
    require(digests.pop("FlyBrainTrauma.sha256", None), "Missing mod manifest")
    lines = (mods / "FlyBrainTrauma.sha256").read_text(encoding="utf-8").splitlines()
    require(sorted(lines) == sorted(f"{digest}  {name}" for name, digest in digests.items()), "Invalid mod manifest")
    library = validate_mod(mods, build, digests)
    verify_native(library, build["evidence"]["platform"], build["backend"])
    return {name: (mods / name).read_bytes() for name in digests}


def symbol_files(source: Path, build: dict) -> dict:
    root = source / "symbols"
    listed = build["evidence"]["symbols"]
    require(isinstance(listed, list) and len(listed) == len(set(listed)), "Invalid symbols list")
    if not install.plain(root, optional=True):
        require(not listed, "Missing symbols")
        return {}

    _, _, _, library, _ = install.TARGETS[build["target"]]
    allowed = {"FlyBrainTrauma.pdb", "FlyBrainTrauma.Core.pdb", "FlyBrainTrauma.Client.pdb",
               Path(library).stem + ".pdb", library + ".debug"}
    if library.endswith(".dylib"):
        allowed.update({library + ".dSYM/Contents/Info.plist", library + ".dSYM/Contents/Resources/DWARF/" + library})
    names = install.hashes(root)
    require(names.keys() <= allowed and {name.split("/")[0] for name in names} == set(listed), "Unexpected symbols")
    return {name: (root / name).read_bytes() for name in names}


def required_licenses(build: dict) -> set:
    platform = {"linux": LINUX, "windows": WINDOWS, "mac": MAC, "mac-arm64": MAC}[build["evidence"]["platform"]]
    runtime = {"hip": HIP, "metal": METAL}.get(build["backend"], set())
    return COMMON | platform | runtime


def documents(build: dict) -> dict:
    release = ROOT / "release"
    install.plain(release)
    notices = install.hashes(release / "licenses")
    require(required_licenses(build) <= notices.keys() <= COMMON | HIP | METAL | MAC | WINDOWS | LINUX,
            "Missing or unexpected third-party licenses")

    paths = {"README.md": ROOT / "README.md", "LICENSE": ROOT / "LICENSE", "NOTICE": release / "NOTICE"}
    paths.update({"licenses/" + name: release / "licenses" / name for name in notices})
    paths.update({name: ROOT / "tools/install" / name for name in ("install.py", "install.sh", "Install.ps1")})
    paths["game_runtime.py"] = ROOT / "tools/scripts/game_runtime.py"

    for path in paths.values():
        install.plain(path, directory=False)
        require(path.stat().st_size > 0, f"Empty release file {path.name}")

    return {name: path.read_bytes().replace(b"\r\n", b"\n") for name, path in paths.items()}


def checksum(files: dict) -> bytes:
    return "".join(f"{hashlib.sha256(files[name]).hexdigest()}  {name}\n" for name in sorted(files)).encode()


def notices(files: dict) -> dict:
    return {name: content for name, content in files.items() if name.startswith("licenses/")
            or name in ("LICENSE", "NOTICE")}


def file_mode(name: str) -> int:
    return 0o755 if name.endswith(("/install.sh", "/" + install.HELPER)) else 0o644


def archive(directory: Path, stem: str, files: dict, build: dict) -> Path:
    files = files | {"build.json": (json.dumps(build, indent=2, sort_keys=True) + "\n").encode()}
    files["SHA256SUMS"] = checksum(files)
    members = {stem + "/" + name: files[name] for name in sorted(files)}
    if build["target"].startswith("linux-"):
        path = directory / (stem + ".tar.gz")
        with path.open("xb") as raw, gzip.GzipFile(filename="", fileobj=raw, mode="wb", mtime=0) as gzip_stream, \
                tarfile.open(fileobj=gzip_stream, mode="w") as output:
            for name, content in members.items():
                info = tarfile.TarInfo(name)
                info.mode = file_mode(name)
                info.size = len(content)
                output.addfile(info, io.BytesIO(content))
        with tarfile.open(path) as packed:
            require(packed.getnames() == list(members), "Unexpected tar members")
            for entry in packed:
                require(entry.isfile() and packed.extractfile(entry).read() == members[entry.name], "Tar verification failed")
    else:
        path = directory / (stem + ".zip")
        with zipfile.ZipFile(path, mode="x") as output:
            for name, content in members.items():
                info = zipfile.ZipInfo(name)
                info.create_system = 3
                info.external_attr = (stat.S_IFREG | file_mode(name)) << 16
                output.writestr(info, content, compress_type=zipfile.ZIP_DEFLATED)
        with zipfile.ZipFile(path) as packed:
            require(packed.namelist() == list(members), "Unexpected zip members")
            for name in members:
                require(packed.read(name) == members[name], "Zip verification failed")
    return path


def smoke(directory: Path, path: Path, stem: str, build: dict):
    if path.suffix == ".zip":
        with zipfile.ZipFile(path) as packed:
            packed.extractall(directory)
    else:
        with tarfile.open(path) as packed:
            packed.extractall(directory, filter="data")
    root = directory / stem
    verified, _ = install.read_package(root)
    require(build == verified, "Build metadata changed")
    game = directory / "Game files"
    make_game(game, build["evidence"]["platform"], build["game_version"])
    command = [sys.executable, "-I", "-B", root / "install.py", "--game-dir"]
    pristine = install.hashes(game)
    subprocess.run([*command, game, "--dry-run"], check=True)
    install.compare(install.hashes(game), pristine, game)
    subprocess.run([*command, game], check=True)
    expected = install.hashes(game / "LocalMods")
    install.compare(expected, {"FlyBrainTrauma/" + name: digest for name, digest in
                               install.hashes(root / "FlyBrainTrauma").items()}, game / "LocalMods")

    previous = directory / "Existing game"
    make_game(previous, build["evidence"]["platform"], build["game_version"])
    mods = previous / "LocalMods"
    for mod in ("FlyBrainTrauma", "FlyBrainOverlay"):
        (mods / mod).mkdir(parents=True)
        (mods / mod / "filelist.xml").write_text(f'<contentpackage name="{mod}" modversion="0.1.6"/>')
        (mods / mod / "obsolete.dll").write_bytes(b"obsolete")
        (mods / mod / "settings.ini").write_text("owner=" + mod)
    expected["FlyBrainTrauma/settings.ini"] = install.sha256(mods / "FlyBrainTrauma/settings.ini")
    expected["FlyBrainTrauma/Overlay/settings.ini"] = install.sha256(mods / "FlyBrainOverlay/settings.ini")
    checkpoint = mods / "FlyBrainTrauma/Brains/crew.fbt"
    checkpoint.parent.mkdir()
    checkpoint.write_bytes(b"checkpoint")
    expected["FlyBrainTrauma/Brains/crew.fbt"] = install.sha256(checkpoint)
    config = previous / "config_player.xml"
    original = ('<config><contentpackages><regularpackages><!--FlyBrainOverlay-->'
                '<package path="LocalMods/FlyBrainOverlay/filelist.xml" />'
                '</regularpackages></contentpackages></config>').encode("utf-8-sig")
    config.write_bytes(original)
    before = install.hashes(mods)
    subprocess.run([*command, previous], check=True)
    install.compare(install.hashes(mods), expected, mods)
    packages = ElementTree.parse(config).findall(".//regularpackages/package")
    require(not any("FlyBrainOverlay" in entry.get("path", "") for entry in packages), "Legacy overlay still active")
    subprocess.run([*command, previous, "--rollback"], check=True)
    install.compare(install.hashes(mods), before, mods)
    require(config.read_bytes() == original, "Rollback did not restore mod activation")


def assemble(source: Path, version: str, revision: str, out: Path, local: bool, *, skip_tests=False):
    build = metadata(source, version, revision, local, skip_tests=skip_tests)
    symbols = symbol_files(source, build)
    files = mod_files(source, build) | documents(build)
    base = f"FlyBrainTrauma-v{version}-{build['target']}"
    label = "-local" if local else ""
    out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out) as stage:
        directory = Path(stage).resolve()
        binary = archive(directory, base + label, files, build)
        outputs = [binary]
        if symbols:
            symbols.update(notices(files))
            outputs.append(archive(directory, base + "-symbols" + label, symbols, build))

        for path in outputs:
            require(not os.path.lexists(out / path.name), f"Already exists: {path.name}")

        if not skip_tests:
            smoke(directory, binary, base + label, build)

        for path in outputs:
            os.link(path, out / path.name)
            print(out / path.name)


def main():
    parser = argparse.ArgumentParser(allow_abbrev=False)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--local", action="store_true")
    parser.add_argument("--skip-tests", action="store_true")
    args = parser.parse_args()
    assemble(args.input, args.version, args.revision, args.out, args.local, skip_tests=args.skip_tests)


if __name__ == "__main__":
    main()
