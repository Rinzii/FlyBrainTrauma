import json
import sys
import unittest
from pathlib import Path
from unittest.mock import patch
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import test_package_release
import test_release
import workshop
from workshop import install, package, release


class WorkshopTests(unittest.TestCase):
    def bundle(self, *targets):
        for index, target in enumerate(targets):
            fixture = test_release.BundleTests()
            self.addCleanup(fixture.doCleanups)
            image = test_package_release.native_image(install.TARGETS[target][0])
            if target.endswith("-hip"):
                image += b"gfx1030"

            with patch.object(test_package_release, "host_target", return_value=target), \
                    patch.object(test_package_release, "native_image", return_value=image):
                fixture.setUp()

            if target.endswith("-hip"):
                fixture.evidence["validation"]["auto"]["fallback"] = 2

            if index == 0:
                self.args = fixture.args
                self.content = fixture.root / "workshop"
            else:
                fixture.input = self.args.input

            with patch.object(test_package_release.package, "check_game"):
                fixture.binary()

        self.args.expected_targets = ",".join(targets)
        self.digest = release.run(self.args)

    def stage(self, **changes):
        options = dict(folder=self.args.out, out=self.content, version=self.args.version,
                       revision=self.args.revision, targets=self.args.expected_targets, digest=self.digest)
        workshop.stage(**(options | changes))

    def test_combined_workshop_content(self):
        self.bundle("linux-x64-cpu", "windows-x64-cpu", "macos-x64")
        self.content.mkdir()
        argv = ["workshop.py", "--input", str(self.args.out), "--out", str(self.content),
                "--version", self.args.version, "--revision", self.args.revision,
                "--targets", self.args.expected_targets, "--digest", self.digest]
        with patch.object(sys, "argv", argv):
            workshop.main()

        source = f"FlyBrainTrauma-{self.args.version}-source.tar.gz"
        expected = {source: (self.args.out / source).read_bytes()}
        for archive in self.args.input.iterdir():
            files = release.read_archive(archive)
            expected.update(package.notices(files))
            expected.update({name.removeprefix("FlyBrainTrauma/"): body for name, body in files.items()
                             if name.startswith("FlyBrainTrauma/")})

        self.assertEqual(set(install.hashes(self.content)), set(expected))
        for name, body in expected.items():
            self.assertEqual((self.content / name).read_bytes(), body)

    def test_workshop_declares_only_selected_platforms(self):
        self.bundle("windows-x64-hip", "macos-x64", "macos-arm64")
        self.stage()
        info = ElementTree.parse(self.content / "PluginInfo.xml")
        assemblies = info.findall("MainAssemblyInfo")
        self.assertCountEqual([entry.get("platforms") for entry in assemblies], ["Windows", "Windows", "Mac", "Mac"])
        self.assertFalse((self.content / "Linux").exists())

    def test_mixed_manifest_line_endings(self):
        original = package.mod_files

        def windows_newlines(source, build):
            files = original(source, build)
            if build["target"] == "windows-x64-hip":
                for name in ("FlyBrainTrauma/PluginInfo.xml", "FlyBrainTrauma/filelist.xml"):
                    files[name] = files[name].replace(b"\n", b"\r\n")

            return files

        with patch.object(package, "mod_files", side_effect=windows_newlines):
            self.bundle("windows-x64-hip", "macos-x64")

        self.stage()

        for name in ("PluginInfo.xml", "filelist.xml"):
            self.assertNotIn(b"\r", (self.content / name).read_bytes())

    def test_all_release_targets(self):
        targets = release.bootstrap.TARGETS
        self.bundle(*targets)
        with patch.object(release, "read_archive", wraps=release.read_archive) as read:
            self.stage()

        names = [call.args[0].name for call in read.call_args_list]
        for target in targets:
            with self.subTest(target=target):
                self.assertEqual(sum(target in name for name in names), 1 if target.endswith("-cpu") else 2)

        reverse = self.content.parent / "reverse"
        self.stage(out=reverse, targets=",".join(reversed(targets)))
        self.assertEqual(install.hashes(self.content), install.hashes(reverse))

        for target in ("windows-x64-hip", "linux-x64-hip", "macos-x64", "macos-arm64"):
            platform, folder, rid, library, backend = install.TARGETS[target]
            native = self.content / folder / "Server/runtimes" / rid / "native" / library
            image = test_package_release.native_image(platform)
            self.assertEqual(native.read_bytes(), image + b"gfx1030" if backend == "hip" else image)

        deps = "Mac/Server/FlyBrainTrauma.deps.json"
        archive = self.args.out / f"FlyBrainTrauma-{self.args.version}-macos-x64.zip"
        expected = json.loads(release.read_archive(archive)["FlyBrainTrauma/" + deps])
        core = "FlyBrainTrauma.Core/" + install.mod_version(self.args.version.removeprefix("v"))
        runtimes = expected["targets"][".NETCoreApp,Version=v8.0"][core]["runtimeTargets"]
        runtimes["runtimes/osx-arm64/native/libfbt.dylib"] = {"rid": "osx-arm64", "assetType": "native"}
        self.assertEqual(json.loads((self.content / deps).read_bytes()), expected)

    def check_mac_conflict(self, name, change):
        original = package.mod_files

        def modified(source, build):
            files = original(source, build)
            if build["target"] == "macos-arm64":
                path = "FlyBrainTrauma/" + name
                files[path] = change(files[path])

            return files

        with patch.object(package, "mod_files", side_effect=modified):
            self.bundle("macos-x64", "macos-arm64")

        with self.assertRaises(ValueError) as conflict:
            self.stage()

        self.assertIn("Conflicting Workshop file " + name, str(conflict.exception))
        self.assertFalse(self.content.exists())

    def test_conflicting_mac_dependencies(self):
        self.check_mac_conflict("Mac/Server/FlyBrainTrauma.deps.json",
                                lambda body: json.dumps(json.loads(body) | {"libraries": {}}).encode())

    def test_conflicting_mac_assembly(self):
        self.check_mac_conflict("Mac/Client/FlyBrainTrauma.Client.dll", lambda body: body + b"arm64")

    def test_conflicting_plugin_info(self):
        self.check_mac_conflict("PluginInfo.xml", lambda body: body.replace(b'notsyncedinmultiplayer="true"',
                                                                          b'notsyncedinmultiplayer="false"'))

    def test_review_mismatches(self):
        self.bundle("macos-x64")
        for change in (dict(revision="b" * 64), dict(version="v2.0.0"), dict(digest="0" * 64),
                       dict(targets="macos-x64,linux-x64-cpu")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.stage(**change)

        self.assertFalse(self.content.exists())

    def test_existing_content_untouched(self):
        self.bundle("macos-x64")
        self.stage()
        before = install.hashes(self.content)
        with self.assertRaises(ValueError) as occupied:
            self.stage()

        self.assertIn("fresh output directory", str(occupied.exception))
        self.assertEqual(install.hashes(self.content), before)


if __name__ == "__main__":
    unittest.main()
