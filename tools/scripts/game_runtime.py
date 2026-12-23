from __future__ import annotations

import argparse
import json
import struct
import sys
from pathlib import Path

PLATFORMS = {
    "mac": ("Mac", "osx-x64", "libfbt.dylib"),
    "mac-arm64": ("Mac", "osx-arm64", "libfbt.dylib"),
    "windows": ("Windows", "win-x64", "fbt.dll"),
    "linux": ("Linux", "linux-x64", "libfbt.so"),
}
MH_MAGIC_64 = 0xFEEDFACF
CPU_TYPE_X86_64 = 0x01000007
CPU_TYPE_ARM64 = 0x0100000C


class GameError(Exception):
    pass


def monogame_name(platform: str) -> str:
    folder = PLATFORMS[platform][0]
    name = "MacOS" if folder == "Mac" else folder

    return f"MonoGame.Framework.{name}.NetStandard"


def read(path: Path) -> bytes:
    try:
        return path.read_bytes()
    except OSError as error:
        raise GameError(f"cannot read {path.name}: {error.strerror}") from error


def pe_header(path: Path, image: bytes) -> tuple[int, int, int, int]:
    if len(image) < 64 or image[:2] != b"MZ":
        raise GameError(f"{path.name} has no DOS header")

    offset = struct.unpack_from("<I", image, 60)[0]
    if offset < 64 or offset + 24 > len(image) or image[offset:offset + 4] != b"PE\0\0":
        raise GameError(f"{path.name} has no PE header")

    machine, sections, size, flags = struct.unpack_from("<HH12xHH", image, offset + 4)
    section_table = offset + 24 + size
    if not sections or not flags & 2 or size < 96 or section_table + 40 * sections > len(image):
        raise GameError(f"{path.name} has an invalid PE header")

    magic = struct.unpack_from("<H", image, offset + 24)[0]
    if magic not in (0x10B, 0x20B) or (magic == 0x20B and size < 112):
        raise GameError(f"{path.name} has an invalid PE optional header")

    directories = 112 if magic == 0x20B else 96
    if size < directories + 15 * 8:
        return machine, magic, flags, 0

    cli, length = struct.unpack_from("<II", image, offset + 24 + directories + 14 * 8)
    if not cli:
        return machine, magic, flags, 0

    for section in range(section_table, section_table + 40 * sections, 40):
        address, extent, raw = struct.unpack_from("<III", image, section + 12)
        if 72 <= length and address <= cli and cli + length <= address + extent and raw + extent <= len(image):
            return machine, magic, flags, raw + cli - address

    raise GameError(f"invalid managed header in {path.name}")


def check_native(path: Path, platform: str, library: bool = True) -> None:
    image = read(path)
    if platform == "windows":
        machine, magic, flags, cli = pe_header(path, image)
        if machine != 0x8664 or magic != 0x20B or bool(flags & 0x2000) != library or cli:
            raise GameError(f"{path.name} is not an x86-64 PE32+ {'DLL' if library else 'executable'}")
    elif platform == "linux":
        if len(image) < 64 or image[:7] != b"\x7fELF\x02\x01\x01" or image[7] not in (0, 3):
            raise GameError(f"{path.name} is not a 64-bit little-endian Linux ELF image")

        kind, machine, version = struct.unpack_from("<HHI", image, 16)
        offset = struct.unpack_from("<Q", image, 32)[0]
        size, count = struct.unpack_from("<HH", image, 54)
        if machine != 62 or version != 1 or offset < 64 or size != 56 or offset + size * count > len(image):
            raise GameError(f"{path.name} has an invalid x86-64 ELF header")

        segments = {struct.unpack_from("<I", image, offset + i * size)[0] for i in range(count)}
        shared = kind == 3 and 2 in segments and 3 not in segments
        executable = kind == 2 or kind == 3 and 3 in segments
        if 1 not in segments or not (shared if library else executable):
            raise GameError(f"{path.name} is not a Linux {'shared library' if library else 'executable'}")
    elif platform in ("mac", "mac-arm64"):
        expected = CPU_TYPE_ARM64 if platform == "mac-arm64" else CPU_TYPE_X86_64
        if len(image) < 32 or struct.unpack_from("<II4xI", image) != (MH_MAGIC_64, expected, 6 if library else 2):
            raise GameError(f"{path.name} is not a thin {PLATFORMS[platform][1]} Mach-O {'library' if library else 'executable'}")
    else:
        raise GameError(f"unsupported platform {platform}")


def metadata(path: Path) -> dict:
    try:
        document = json.loads(read(path))
    except ValueError as error:
        raise GameError(f"invalid {path.name}: {error}") from error

    if not isinstance(document, dict):
        raise GameError(f"expected an object in {path.name}")

    return document


def detect_platform(game_dir: Path) -> str:
    deps = metadata(game_dir / "DedicatedServer.deps.json")
    target = deps.get("runtimeTarget")
    for platform, (_, rid, _) in PLATFORMS.items():
        if isinstance(target, dict) and target.get("name") == f".NETCoreApp,Version=v8.0/{rid}":
            return platform

    raise GameError(f"unsupported DedicatedServer runtime target {target}")


def check_assembly(path: Path, platform: str, version: str) -> None:
    image = read(path)
    machine, magic, _, cli = pe_header(path, image)
    native = 0xAA64 if platform == "mac-arm64" else 0x8664
    if not cli or b"BSJB\x01\0\x01\0" not in image:
        raise GameError(f"missing managed metadata in {path.name}")

    flags = struct.unpack_from("<I", image, cli + 16)[0]
    any_cpu = machine == 0x14C and magic == 0x10B and flags & 3 == 1
    if not any_cpu and (machine, magic) != (native, 0x20B):
        raise GameError(f"{path.name} is not a compatible managed assembly for {platform}")

    marker = "VS_VERSION_INFO\0".encode("utf-16le")
    offset = image.find(marker) - 6
    if offset < 0 or offset + 40 > len(image):
        raise GameError(f"missing version metadata in {path.name}")

    length = struct.unpack_from("<H", image, offset)[0]
    resource = image[offset:offset + length]
    if len(resource) != length or f"InternalName\0{path.name}\0".encode("utf-16le") not in resource:
        raise GameError(f"unexpected assembly identity in {path.name}")

    if f"Assembly Version\0{version}\0".encode("utf-16le") not in resource:
        raise GameError(f"{path.name} does not match assembly version {version}")


def verify_host(game_dir: Path, name: str, platform: str, version: str) -> None:
    _, rid, _ = PLATFORMS[platform]
    check_native(game_dir / (name + ".exe" if platform == "windows" else name), platform, library=False)
    config = metadata(game_dir / f"{name}.runtimeconfig.json")
    options = config.get("runtimeOptions")
    if not isinstance(options, dict) or options.get("tfm") != "net8.0":
        raise GameError(f"{name} requires a net8.0 game runtime")

    deps = metadata(game_dir / f"{name}.deps.json")
    expected = f".NETCoreApp,Version=v8.0/{rid}"
    try:
        actual = deps["runtimeTarget"]["name"]
        if actual != expected:
            raise GameError(f"{name} runtime target {actual} does not match {expected}")

        target = deps["targets"][actual]
        versions = [key.split("/", 1)[1] for key in target if key.startswith(name + "/")]
        if versions != [version]:
            raise GameError(f"{name} versions {versions} do not match required version {version}")

        host = target[f"{name}/{version}"]
        if name + ".dll" not in host["runtime"]:
            raise GameError(f"missing {name}.dll runtime entry")

        check_assembly(game_dir / f"{name}.dll", platform, version)
        assemblies = ["BarotraumaCore", "XNATypes", "Farseer.NetStandard", "System.Collections.Immutable", "System.Reflection.Metadata"]
        if name == "Barotrauma":
            monogame = monogame_name(platform)
            if [key for key in host["dependencies"] if key.startswith("MonoGame.Framework.")] != [monogame]:
                raise GameError(f"expected {monogame} in {name}.deps.json")

            assemblies.append(monogame)

        for assembly in assemblies:
            dll = assembly + ".dll"
            dependency = host["dependencies"].get(assembly)
            matches = [
                asset
                for key, entry in target.items()
                if key.startswith(assembly + "/") and (dependency is None or key == f"{assembly}/{dependency}")
                for path, asset in entry["runtime"].items()
                if path.split("/")[-1] == dll
            ]
            if len(matches) != 1:
                raise GameError(f"expected one {dll} runtime entry in {name}.deps.json")

            parts = matches[0]["assemblyVersion"].split(".")
            assembly_version = ".".join(parts + ["0"] * (4 - len(parts)))
            check_assembly(game_dir / dll, platform, assembly_version)
    except (KeyError, AttributeError, TypeError) as error:
        raise GameError(f"incomplete {name}.deps.json: {error}") from error


def verify(game_dir: Path, platform: str, version: str, server_only: bool = False) -> dict:
    detected = detect_platform(game_dir)
    if detected != platform:
        raise GameError(f"DedicatedServer requires {detected}, requested {platform}")

    _, rid, library = PLATFORMS[platform]
    check_native(game_dir / library.replace("fbt", "coreclr"), platform)
    verify_host(game_dir, "DedicatedServer", platform, version)
    if not server_only:
        verify_host(game_dir, "Barotrauma", platform, version)

    return {
        "platform": platform,
        "rid": rid,
        "architecture": rid.split("-")[1],
        "version": version,
        "monogame": None if server_only else monogame_name(platform),
        "framework": "net8.0",
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify the installed Barotrauma runtime before building or installing mods.")
    parser.add_argument("--game-dir", required=True, type=Path)
    parser.add_argument("--platform", choices=PLATFORMS)
    parser.add_argument("--version", required=True)
    parser.add_argument("--server-only", action="store_true")
    args = parser.parse_args()
    try:
        platform = args.platform or detect_platform(args.game_dir)
        print(json.dumps(verify(args.game_dir, platform, args.version, args.server_only), sort_keys=True))
    except GameError as error:
        print(f"game_runtime: {error}", file=sys.stderr)
        return 1

    return 0


if __name__ == "__main__":
    sys.exit(main())
