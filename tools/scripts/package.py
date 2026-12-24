from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
from pathlib import Path
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import game_runtime
from game_runtime import PLATFORMS, GameError as PackageError

PACKAGE_NAME = "FlyBrainTrauma"
CLIENT_DLL = "FlyBrainTrauma.Client.dll"
CORE_PREFIX = "FlyBrainTrauma.Core/"
PLUGIN_FILES = ("FlyBrainTrauma.dll", "FlyBrainTrauma.Core.dll", "FlyBrainTrauma.deps.json")


def add_native_asset(deps: dict, platform: str = "mac") -> None:
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    cores = [name for name in target if name.startswith(CORE_PREFIX)]
    if len(cores) != 1:
        raise PackageError(f"expected one {CORE_PREFIX} entry in the dependency file, found {len(cores)}")

    _, rid, filename = PLATFORMS[platform]
    # AssemblyDependencyResolver finds the native library through this entry.
    target[cores[0]]["runtimeTargets"] = {f"runtimes/{rid}/native/{filename}": {"rid": rid, "assetType": "native"}}


def plugin_info(templates: Path, folder: str) -> ElementTree.ElementTree:
    tree = ElementTree.parse(templates / "PluginInfo.xml")
    assemblies = tree.findall(f"MainAssemblyInfo[@platforms='{folder}']")
    paths = {entry.attrib["targets"]: entry.attrib["assemblypath"] for entry in assemblies}
    expected = {
        "Client": f"%ModDir%/{folder}/Client/{CLIENT_DLL}",
        "Server": f"%ModDir%/{folder}/Server/{PLUGIN_FILES[0]}",
    }

    if paths != expected or len(assemblies) != 2:
        raise PackageError(f"missing or duplicate plugin declaration for {folder}")

    ElementTree.indent(tree)

    return tree


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)

    return digest.hexdigest()


def check_game(platform: str, game_dir: Path | None, version: str | None) -> None:
    if game_dir is None:
        if platform == "mac-arm64" or version is not None:
            raise PackageError("--game-dir is required to verify this game target")

        return

    repository = Path(__file__).resolve().parents[2]
    project = ElementTree.parse(repository / "plugin/Server/FlyBrainTrauma.csproj")
    target = project.find(".//AssemblyMetadata[@Include='GameVersion']").attrib["Value"]
    if version is not None and version != target:
        raise PackageError(f"plugin targets game version {target}, requested {version}")

    game_runtime.verify(game_dir, platform, target)


def reference_platform(platform: str, mac_x64_references: bool) -> str:
    if not mac_x64_references:
        return platform

    if platform != "mac-arm64":
        raise PackageError("Mac x64 references are only for the Mac ARM64 build")

    return "mac"


def assemble(plugin_dir: Path, library: Path, graph: Path, templates: Path, out: Path, platform: str = "mac",
             *, client_dll: Path, game_dir: Path | None = None, version: str | None = None,
             mac_x64_references: bool = False) -> Path:
    root = out / PACKAGE_NAME
    if root.exists() or (out / f"{PACKAGE_NAME}.sha256").exists():
        raise PackageError(f"{out} already contains {PACKAGE_NAME}")

    if mac_x64_references and game_dir is None:
        raise PackageError("Mac x64 references require a game directory")

    check_game(reference_platform(platform, mac_x64_references), game_dir, version)
    game_runtime.check_native(library, platform)
    framework = game_runtime.monogame_name(platform)
    if framework.encode() not in game_runtime.read(client_dll):
        raise PackageError(f"{client_dll} does not reference {framework}")

    if not graph.is_file():
        raise PackageError(f"{graph} is missing")

    for name in PLUGIN_FILES:
        if not (plugin_dir / name).is_file():
            raise PackageError(f"{plugin_dir / name} is missing")

    folder, rid, filename = PLATFORMS[platform]
    info = plugin_info(templates, folder)
    deps = json.loads((plugin_dir / PLUGIN_FILES[-1]).read_text())
    add_native_asset(deps, platform)

    client = root / folder / "Client"
    server = root / folder / "Server"
    native = server / "runtimes" / rid / "native"
    data = root / "Data"
    for directory in (client, native, data):
        directory.mkdir(parents=True)

    filelist = (templates / "filelist.xml").read_bytes()
    (root / "filelist.xml").write_bytes(filelist.replace(b"\r\n", b"\n"))
    (root / "PluginInfo.xml").write_bytes(ElementTree.tostring(info.getroot(), encoding="utf-8", xml_declaration=True))

    for name in PLUGIN_FILES[:-1]:
        shutil.copy2(plugin_dir / name, server / name)

    (server / PLUGIN_FILES[-1]).write_text(json.dumps(deps, indent=2) + "\n")
    shutil.copy2(client_dll, client / CLIENT_DLL)
    shutil.copy2(library, native / filename)
    shutil.copy2(graph, data / graph.name)

    return write_manifest(root)


def write_manifest(root: Path) -> Path:
    out = root.parent
    manifest = out / f"{root.name}.sha256"
    lines = [f"{sha256(path)}  {path.relative_to(out).as_posix()}" for path in sorted(root.rglob("*")) if path.is_file()]
    manifest.write_text("\n".join(lines) + "\n")

    return manifest


def main() -> int:
    repository = Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(description="Assemble the Barotrauma content package from built artifacts.")
    parser.add_argument("--platform", choices=PLATFORMS, default="mac")
    parser.add_argument("--game-dir", type=Path)
    parser.add_argument("--version")
    parser.add_argument("--plugin-dir", type=Path, default=repository / "plugin/Server/bin/Release/net8.0")
    parser.add_argument("--library", type=Path)
    parser.add_argument("--client-dll", type=Path)
    parser.add_argument("--graph", type=Path, default=repository / "cache/malecns-v1.0.fbg")
    parser.add_argument("--out", type=Path, default=repository / "out/build-package")
    args = parser.parse_args()

    try:
        folder, rid, filename = PLATFORMS[args.platform]
        build = "build-x86_64" if args.platform == "mac" else f"build-{rid}"
        library = args.library or repository / "out" / build / "engine" / filename
        client = repository / "plugin/Client/bin/Release"
        if folder != "Mac":
            client /= folder

        manifest = assemble(args.plugin_dir, library, args.graph, repository / "package", args.out, args.platform,
                            client_dll=args.client_dll or client / "net8.0" / CLIENT_DLL,
                            game_dir=args.game_dir, version=args.version)
    except (PackageError, OSError, ElementTree.ParseError, json.JSONDecodeError) as error:
        print(f"package: {error}", file=sys.stderr)

        return 1

    print(manifest.read_text(), end="")

    return 0


if __name__ == "__main__":
    sys.exit(main())
