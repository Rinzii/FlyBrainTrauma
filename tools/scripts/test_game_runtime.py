from __future__ import annotations

import json
import struct
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import game_runtime


def native_image(platform: str, library: bool = True) -> bytes:
    if platform == "linux":
        segments = (1, 2) if library else (1, 2, 3)
        header = bytearray(64)
        struct.pack_into("<7s9xHHI8xQ14xHH", header, 0, b"\x7fELF\x02\x01\x01", 3, 62, 1, 64, 56, len(segments))

        return bytes(header) + b"".join(struct.pack("<I52x", segment) for segment in segments)

    if platform == "windows":
        header = b"MZ" + bytes(58) + struct.pack("<I", 64) + b"PE\0\0"

        return header + struct.pack("<HH12xHHH", 0x8664, 1, 240, 0x2022 if library else 0x22, 0x20B) + bytes(238 + 40)

    cpu = 0x0100000C if platform == "mac-arm64" else 0x01000007

    return struct.pack("<IIII16x", 0xFEEDFACF, cpu, 3, 6 if library else 2)


def assembly_image(name: str, version: str, platform: str, *, pe32: bool = False, flags: int = 1) -> bytes:
    header = bytearray(native_image("windows"))
    if pe32:
        struct.pack_into("<H", header, 68, 0x14C)
        struct.pack_into("<H", header, 88, 0x10B)
    elif platform == "mac-arm64":
        struct.pack_into("<H", header, 68, 0xAA64)

    struct.pack_into("<II", header, 88 + (96 if pe32 else 112) + 14 * 8, 8192, 72)
    struct.pack_into("<III", header, 88 + 240 + 12, 8192, 72, len(header))
    header += struct.pack("<I12xI52x", 72, flags)
    resource = f"VS_VERSION_INFO\0\0InternalName\0{name}.dll\0Assembly Version\0{version}\0".encode("utf-16le")

    return bytes(header) + b"BSJB\x01\0\x01\0" + struct.pack("<H4x", 6 + len(resource)) + resource


def make_game(path: Path, platform: str, version: str = "1.15.41.0", server_only: bool = False) -> None:
    path.mkdir(parents=True, exist_ok=True)
    _, rid, library = game_runtime.PLATFORMS[platform]
    (path / library.replace("fbt", "coreclr")).write_bytes(native_image(platform))
    expected = f".NETCoreApp,Version=v8.0/{rid}"
    common = {"BarotraumaCore": "1.0.0", "XNATypes": "1.0.0", "System.Collections.Immutable": "9.0.0",
              "System.Reflection.Metadata": "9.0.0", "Farseer.NetStandard": "3.5.0"}
    for name in (["DedicatedServer"] if server_only else ["DedicatedServer", "Barotrauma"]):
        executable = name + ".exe" if platform == "windows" else name
        (path / executable).write_bytes(native_image(platform, library=False))
        (path / f"{name}.dll").write_bytes(assembly_image(name, version, platform))
        (path / f"{name}.runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {"tfm": "net8.0"}}))
        if name == "Barotrauma":
            common[game_runtime.monogame_name(platform)] = "3.7.0"

        target = {f"{name}/{version}": {"runtime": {f"{name}.dll": {}}, "dependencies": common}}
        for assembly, assembly_version in common.items():
            if not (path / f"{assembly}.dll").exists():
                (path / f"{assembly}.dll").write_bytes(assembly_image(assembly, assembly_version + ".0", platform))

            target[f"{assembly}/{assembly_version}"] = {"runtime": {f"{assembly}.dll": {"assemblyVersion": assembly_version}}}

        deps = {"runtimeTarget": {"name": expected}, "targets": {expected: target}}
        (path / f"{name}.deps.json").write_text(json.dumps(deps))


class RuntimeTests(unittest.TestCase):
    def setUp(self) -> None:
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)

    def test_supported_runtime_layouts(self) -> None:
        for platform, (_, rid, _) in game_runtime.PLATFORMS.items():
            with self.subTest(platform=platform):
                game = self.root / platform
                make_game(game, platform)
                info = game_runtime.verify(game, platform, "1.15.41.0")
                self.assertEqual(info["rid"], rid)
                self.assertEqual(info["platform"], platform)
                self.assertEqual(info["framework"], "net8.0")
                self.assertEqual(info["architecture"], rid.split("-")[1])
                self.assertEqual(info["monogame"], game_runtime.monogame_name(platform))

    def test_server_only_requires_explicit_opt_in(self) -> None:
        make_game(self.root, "linux", server_only=True)
        info = game_runtime.verify(self.root, "linux", "1.15.41.0", server_only=True)
        self.assertIsNone(info["monogame"])
        with self.assertRaises(game_runtime.GameError):
            game_runtime.verify(self.root, "linux", "1.15.41.0")

    def test_pe32_requires_managed_any_cpu_and_cannot_be_a_native_library(self) -> None:
        for flags in (1, 3):
            path = self.root / f"Managed{flags}.dll"
            path.write_bytes(assembly_image(path.stem, "1.0.0.0", "windows", pe32=True, flags=flags))
            if flags == 1:
                game_runtime.check_assembly(path, "windows", "1.0.0.0")
            else:
                with self.assertRaises(game_runtime.GameError):
                    game_runtime.check_assembly(path, "windows", "1.0.0.0")

        managed = self.root / "Managed64.dll"
        managed.write_bytes(assembly_image(managed.stem, "1.0.0.0", "windows"))
        with self.assertRaises(game_runtime.GameError):
            game_runtime.check_native(managed, "windows")

    def test_refuses_wrong_version_or_platform(self) -> None:
        make_game(self.root, "mac")
        for platform, version in (("mac", "1.15.40.0"), ("mac-arm64", "1.15.41.0"), ("windows", "1.15.41.0")):
            with self.assertRaises(game_runtime.GameError):
                game_runtime.verify(self.root, platform, version)

    def test_requires_each_file(self) -> None:
        make_game(self.root, "windows")
        for path in list(self.root.iterdir()):
            with self.subTest(missing=path.name):
                hidden = path.rename(path.with_suffix(".absent"))
                with self.assertRaises(game_runtime.GameError):
                    game_runtime.verify(self.root, "windows", "1.15.41.0")

                hidden.rename(path)

    def test_incompatible_files(self) -> None:
        cases = {
            "DedicatedServer": native_image("mac-arm64", False),
            "Barotrauma": native_image("mac"),
            "libcoreclr.dylib": native_image("linux"),
            "Barotrauma.dll": assembly_image("Barotrauma", "1.15.40.0", "mac"),
            "DedicatedServer.dll": assembly_image("DedicatedServer", "1.15.41.0", "mac-arm64"),
            "BarotraumaCore.dll": assembly_image("XNATypes", "1.0.0.0", "mac"),
            "XNATypes.dll": native_image("windows"),
            "Farseer.NetStandard.dll": assembly_image("Farseer.NetStandard", "3.5.0.0", "mac")[:-180],
            "MonoGame.Framework.MacOS.NetStandard.dll": b"not an assembly",
            "Barotrauma.runtimeconfig.json": b'{"runtimeOptions":{"tfm":"net7.0"}}',
            "DedicatedServer.runtimeconfig.json": b"[]",
            "DedicatedServer.deps.json": b"{}",
            "Barotrauma.deps.json": b"bad json",
        }
        make_game(self.root, "mac")
        for filename, replacement in cases.items():
            with self.subTest(file=filename):
                path = self.root / filename
                original = path.rename(path.with_suffix(".saved"))
                path.write_bytes(replacement)
                with self.assertRaises(game_runtime.GameError):
                    game_runtime.verify(self.root, "mac", "1.15.41.0")

                path.rename(path.with_suffix(path.suffix + ".invalid"))
                original.rename(path)

    def test_rejects_disagreement_between_client_and_server(self) -> None:
        make_game(self.root, "linux")
        path = self.root / "Barotrauma.deps.json"
        document = json.loads(path.read_text())
        target = document["targets"][document["runtimeTarget"]["name"]]
        dependencies = target["Barotrauma/1.15.41.0"]["dependencies"]
        dependencies["MonoGame.Framework.Windows.NetStandard"] = "3.7.0"
        path.write_text(json.dumps(document))
        with self.assertRaises(game_runtime.GameError) as error:
            game_runtime.verify(self.root, "linux", "1.15.41.0")

        self.assertIn("MonoGame", str(error.exception))
        document = json.loads(path.read_text())
        document["runtimeTarget"]["name"] = ".NETCoreApp,Version=v8.0/win-x64"
        path.write_text(json.dumps(document))
        with self.assertRaises(game_runtime.GameError) as error:
            game_runtime.verify(self.root, "linux", "1.15.41.0")

        self.assertIn("runtime target", str(error.exception))


if __name__ == "__main__":
    unittest.main()
