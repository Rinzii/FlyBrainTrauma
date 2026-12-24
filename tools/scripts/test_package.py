from __future__ import annotations

import json
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import package  # noqa: E402
from test_game_runtime import make_game, native_image

THIN_X86_64 = native_image("mac")
THIN_ARM64 = native_image("mac-arm64")
PE_X64 = native_image("windows")
TEMPLATES = Path(__file__).resolve().parents[2] / "package"
DEPS = {
    "runtimeTarget": {"name": ".NETCoreApp,Version=v8.0", "signature": ""},
    "targets": {
        ".NETCoreApp,Version=v8.0": {
            "FlyBrainTrauma/0.1.0": {"dependencies": {"FlyBrainTrauma.Core": "0.1.0"}, "runtime": {"FlyBrainTrauma.dll": {}}},
            "FlyBrainTrauma.Core/0.1.0": {"runtime": {"FlyBrainTrauma.Core.dll": {}}},
        }
    },
    "libraries": {},
}


class Inputs:
    def __init__(self, root: Path, library_bytes: bytes = THIN_X86_64) -> None:
        self.plugin_dir = root / "plugin"
        self.plugin_dir.mkdir()
        (self.plugin_dir / "FlyBrainTrauma.dll").write_bytes(b"main")
        (self.plugin_dir / "FlyBrainTrauma.Core.dll").write_bytes(b"core")
        (self.plugin_dir / "FlyBrainTrauma.deps.json").write_text(json.dumps(DEPS))
        self.library = root / "libfbt.dylib"
        self.library.write_bytes(library_bytes)
        self.graph = root / "graph.fbg"
        self.graph.write_bytes(b"graph")
        self.templates = TEMPLATES
        self.client = root / "FlyBrainTrauma.Client.dll"
        self.client.write_bytes(b"MonoGame.Framework.MacOS.NetStandard")
        self.out = root / "out"

    def assemble(self, platform: str = "mac") -> Path:
        return package.assemble(self.plugin_dir, self.library, self.graph, self.templates, self.out, platform,
                                client_dll=self.client)


class PackageTests(unittest.TestCase):
    def setUp(self) -> None:
        self.scratch = tempfile.TemporaryDirectory()
        self.root = Path(self.scratch.name)

    def tearDown(self) -> None:
        self.scratch.cleanup()

    def test_lays_out_the_mac_server_package(self) -> None:
        inputs = Inputs(self.root)
        manifest = inputs.assemble()
        package_root = inputs.out / "FlyBrainTrauma"
        expected = {
            "filelist.xml",
            "PluginInfo.xml",
            "Mac/Client/FlyBrainTrauma.Client.dll",
            "Mac/Server/FlyBrainTrauma.dll",
            "Mac/Server/FlyBrainTrauma.Core.dll",
            "Mac/Server/FlyBrainTrauma.deps.json",
            "Mac/Server/runtimes/osx-x64/native/libfbt.dylib",
            "Data/graph.fbg",
        }
        found = {path.relative_to(package_root).as_posix() for path in package_root.rglob("*") if path.is_file()}
        self.assertEqual(found, expected)
        self.assertEqual(len(manifest.read_text().splitlines()), len(expected))

    def test_points_the_core_assembly_at_the_native_library(self) -> None:
        inputs = Inputs(self.root)
        inputs.assemble()
        deps = json.loads((inputs.out / "FlyBrainTrauma/Mac/Server/FlyBrainTrauma.deps.json").read_text())
        core = deps["targets"][".NETCoreApp,Version=v8.0"]["FlyBrainTrauma.Core/0.1.0"]
        self.assertEqual(core["runtimeTargets"], {"runtimes/osx-x64/native/libfbt.dylib": {"rid": "osx-x64", "assetType": "native"}})

    def test_windows_package_uses_the_windows_client_and_runtime(self) -> None:
        inputs = Inputs(self.root, PE_X64)
        inputs.client.write_bytes(b"MonoGame.Framework.Windows.NetStandard")
        manifest = inputs.assemble("windows")
        root = inputs.out / "FlyBrainTrauma"
        server = root / "Windows/Server"
        info, = ElementTree.parse(root / "PluginInfo.xml").findall("MainAssemblyInfo[@platforms='Windows'][@targets='Server']")
        self.assertEqual(info.attrib["platforms"], "Windows")
        self.assertEqual(info.attrib["assemblypath"], "%ModDir%/Windows/Server/FlyBrainTrauma.dll")
        self.assertEqual((server / "FlyBrainTrauma.dll").read_bytes(), b"main")
        self.assertEqual((server / "FlyBrainTrauma.Core.dll").read_bytes(), b"core")
        self.assertEqual((root / "Data/graph.fbg").read_bytes(), b"graph")
        self.assertEqual(len(manifest.read_text().splitlines()), 8)

        deps = json.loads((server / "FlyBrainTrauma.deps.json").read_text())
        core = deps["targets"][deps["runtimeTarget"]["name"]]["FlyBrainTrauma.Core/0.1.0"]
        asset = "runtimes/win-x64/native/fbt.dll"
        self.assertEqual(core["runtimeTargets"], {asset: {"rid": "win-x64", "assetType": "native"}})
        self.assertEqual((server / asset).read_bytes(), PE_X64)

    def test_windows_server_rejects_wrong_machine_executable_and_bad_headers(self) -> None:
        images = [THIN_X86_64, PE_X64[:64], PE_X64[:-1]]
        for offset, value in [(64, 0), (68, 0xAA64), (70, 0), (84, 100), (86, 0x22), (88, 0x10B)]:
            image = bytearray(PE_X64)
            struct.pack_into("<H", image, offset, value)
            images.append(bytes(image))

        for i, image in enumerate(images):
            with self.subTest(case=i):
                library = self.root / f"invalid-{i}.dll"
                library.write_bytes(image)
                with self.assertRaises(package.PackageError):
                    package.game_runtime.check_native(library, "windows")

    def test_rejects_linux_executables_wrong_architecture_and_truncated_images(self) -> None:
        linux = native_image("linux")
        images = [native_image("linux", library=False), THIN_X86_64, linux[:64], linux[:18] + b"\xb7\0" + linux[20:]]
        for i, image in enumerate(images):
            with self.subTest(case=i):
                library = self.root / f"invalid-{i}.so"
                library.write_bytes(image)
                with self.assertRaises(package.PackageError):
                    package.game_runtime.check_native(library, "linux")

    def test_linux_runtime_and_overlay(self) -> None:
        inputs = Inputs(self.root, native_image("linux"))
        inputs.client.write_bytes(b"MonoGame.Framework.Linux.NetStandard")
        inputs.assemble("linux")
        server = inputs.out / "FlyBrainTrauma/Linux/Server"
        native = "runtimes/linux-x64/native/libfbt.so"
        self.assertEqual((server / native).read_bytes(), native_image("linux"))
        deps = json.loads((server / "FlyBrainTrauma.deps.json").read_text())
        core = deps["targets"][deps["runtimeTarget"]["name"]]["FlyBrainTrauma.Core/0.1.0"]
        self.assertEqual(core["runtimeTargets"], {native: {"rid": "linux-x64", "assetType": "native"}})

        client = inputs.out / "FlyBrainTrauma/Linux/Client/FlyBrainTrauma.Client.dll"
        self.assertEqual(client.read_bytes(), inputs.client.read_bytes())

    def test_arm64_package_requires_arm64_game(self) -> None:
        inputs = Inputs(self.root, THIN_ARM64)
        base = [sys.executable, "-I", "-B", package.__file__, "--platform", "mac-arm64", "--library", inputs.library,
                "--client-dll", inputs.client, "--plugin-dir", inputs.plugin_dir, "--graph", inputs.graph, "--out", inputs.out]
        intel = self.root / "intel"
        apple = self.root / "apple"
        make_game(intel, "mac")
        make_game(apple, "mac-arm64")
        for arguments in [[], ["--game-dir", intel], ["--game-dir", apple, "--version", "1.15.40.0"]]:
            with self.subTest(args=arguments):
                failed = subprocess.run(base + arguments, capture_output=True, text=True)
                self.assertEqual(failed.returncode, 1)
                self.assertIn("package:", failed.stderr)
                self.assertFalse((inputs.out / "FlyBrainTrauma").exists())

        subprocess.run(base + ["--game-dir", apple, "--version", "1.15.41.0"], check=True, capture_output=True)
        server = inputs.out / "FlyBrainTrauma/Mac/Server"
        self.assertEqual((server / "runtimes/osx-arm64/native/libfbt.dylib").read_bytes(), THIN_ARM64)

    def test_refuses_a_library_for_another_architecture(self) -> None:
        inputs = Inputs(self.root, THIN_ARM64)
        with self.assertRaises(package.PackageError):
            inputs.assemble()

        self.assertFalse((inputs.out / "FlyBrainTrauma").exists())

    def test_mac_arm64_with_x64_references(self) -> None:
        inputs = Inputs(self.root, THIN_ARM64)
        args = (inputs.plugin_dir, inputs.library, inputs.graph, inputs.templates, inputs.out, "mac-arm64")
        with self.assertRaisesRegex(package.PackageError, "require a game directory"):
            package.assemble(*args, client_dll=inputs.client, mac_x64_references=True)

        game = self.root / "game"
        make_game(game, "mac")
        package.assemble(*args, client_dll=inputs.client, mac_x64_references=True, game_dir=game)
        native = inputs.out / "FlyBrainTrauma/Mac/Server/runtimes/osx-arm64/native/libfbt.dylib"
        self.assertEqual(native.read_bytes(), THIN_ARM64)

    def test_refuses_to_overwrite_an_earlier_package(self) -> None:
        inputs = Inputs(self.root)
        inputs.assemble()
        with self.assertRaises(package.PackageError):
            inputs.assemble()

    def test_refuses_a_dependency_file_without_the_core_assembly(self) -> None:
        deps = json.loads(json.dumps(DEPS))
        del deps["targets"][".NETCoreApp,Version=v8.0"]["FlyBrainTrauma.Core/0.1.0"]
        with self.assertRaises(package.PackageError):
            package.add_native_asset(deps)

    def test_refuses_a_missing_plugin_file(self) -> None:
        inputs = Inputs(self.root)
        (inputs.plugin_dir / "FlyBrainTrauma.Core.dll").unlink()
        with self.assertRaises(package.PackageError):
            inputs.assemble()

    def test_each_game_process_gets_one_entry_in_the_same_multiplayer_manifest(self) -> None:
        manifests = set()
        for platform, folder in (("mac", "Mac"), ("windows", "Windows"), ("linux", "Linux")):
            with self.subTest(platform=platform):
                directory = self.root / platform
                directory.mkdir()
                inputs = Inputs(directory, native_image(platform))
                inputs.client.write_bytes(package.game_runtime.monogame_name(platform).encode())
                inputs.assemble(platform)

                root = inputs.out / "FlyBrainTrauma"
                manifest = root / "PluginInfo.xml"
                manifests.add(manifest.read_bytes())
                entries = ElementTree.parse(manifest).findall(f"MainAssemblyInfo[@platforms='{folder}']")
                self.assertCountEqual([entry.attrib["targets"] for entry in entries], ["Client", "Server"])

                for entry in entries:
                    assembly = Path(entry.attrib["assemblypath"].replace("%ModDir%", str(root)))
                    self.assertEqual(assembly.read_bytes(), b"main" if entry.attrib["targets"] == "Server" else inputs.client.read_bytes())

        self.assertEqual(len(manifests), 1)

    def test_missing_client_leaves_no_partial_mod(self) -> None:
        inputs = Inputs(self.root)
        inputs.client = self.root / "missing.dll"
        with self.assertRaises(package.PackageError):
            inputs.assemble()

        self.assertFalse(inputs.out.exists())

    def test_client_must_reference_the_game_framework(self) -> None:
        inputs = Inputs(self.root)
        inputs.client.write_bytes(b"MonoGame.Framework.Windows.NetStandard")
        with self.assertRaises(package.PackageError):
            inputs.assemble()

        self.assertFalse(inputs.out.exists())

    def test_duplicate_or_missing_plugins_are_rejected(self) -> None:
        inputs = Inputs(self.root)
        inputs.templates = self.root
        tree = ElementTree.parse(TEMPLATES / "PluginInfo.xml")
        root = tree.getroot()
        client = root.find("MainAssemblyInfo[@platforms='Mac'][@targets='Client']")
        root.remove(client)
        for count in (0, 2):
            for _ in range(count):
                root.append(client)

            tree.write(self.root / "PluginInfo.xml")
            with self.assertRaises(package.PackageError):
                inputs.assemble()

            self.assertFalse(inputs.out.exists())


if __name__ == "__main__":
    unittest.main()
