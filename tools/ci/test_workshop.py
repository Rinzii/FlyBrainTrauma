import sys
import unittest
from pathlib import Path
from unittest.mock import patch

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
            with patch.object(test_package_release, "host_target", return_value=target):
                fixture.setUp()

            if index == 0:
                self.args = fixture.args
                self.content = fixture.root / "workshop"
            else:
                fixture.input = self.args.input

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

    def test_conflicting_mac_runtimes(self):
        with patch.object(test_package_release.package, "check_game"):
            self.bundle("macos-x64", "macos-arm64")

        with self.assertRaises(ValueError) as conflict:
            self.stage()

        self.assertIn("Conflicting Workshop file Mac/Server/", str(conflict.exception))
        self.assertFalse(self.content.exists())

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
