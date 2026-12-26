import argparse
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

import release
from release import install, package
from test_package_release import PackageFixture


class SourceTests(unittest.TestCase):
    def test_semver(self):
        self.assertEqual(release.version_number("v1.10.0"), (1, 10, 0))
        self.assertEqual(release.version_number("v0.1.7+rev.2"), (0, 1, 7))
        self.assertEqual(install.mod_version("0.1.7+rev.2"), "0.1.7.2")
        self.assertEqual(release.version_number("v0.1.7-main.42"), (0, 1, 7))
        self.assertEqual(install.mod_version("0.1.7-main.1"), "0.1.7.32769")
        self.assertEqual(install.mod_version("0.1.7-main.32766"), "0.1.7.65534")
        for version in ("v1", "0.2", "0.01.0", "v0.1.7-rc", "v1.2.3.4", "v1.2.+3", "../v1.2.3", "v0.1.7+rev.01",
                        "v0.1.7+rev.70000", "v1.2.3+rev.1-main.1", "v1.2.3-main.1+rev.2", "v1.2.3-main.32767"):
            with self.assertRaises(ValueError):
                release.version_number(version)

    def test_previous_release_uses_merged_semver(self):
        tags = b"v0.9.0\nv0.10.0\nv0.11.0-dev\nv0.11.0\nv0.12.0\n"
        with patch.object(release, "git", side_effect=[b"false", tags, b"Combine crew HUD and server\n"]) as git:
            body = release.changes("0.11.0", "a" * 64, False)
        self.assertIn("v0.10.0.." + "a" * 64, git.call_args.args)
        self.assertIn("Combine crew HUD and server", body)

    def test_previous_release_orders_revisions_by_number(self):
        tags = b"v0.1.6\nv0.1.7\nv0.1.7+rev.1\nv0.1.7+rev.10\nv0.1.7+rev.9\nv0.1.7-main.11\n"
        for version, baseline in (("0.1.8", "v0.1.7+rev.10"), ("0.1.7", "v0.1.6"),
                                  ("0.1.7+rev.10", "v0.1.7+rev.9"), ("0.1.7-main.12", "v0.1.7+rev.10")):
            with self.subTest(version=version), patch.object(release, "git", side_effect=[b"false", tags, b""]):
                self.assertIn(f"Since {baseline}\n", release.changes(version, "a" * 64, False))

    def test_private_and_generated_files_excluded(self):
        for name in (".private/log.md", "plugin/Server/obj/Release/Generated.cs", "tools/bench/crew/CrewProbe.cs",
                     "game/Barotrauma.dll", "engine/src/.cache/scratch.cpp", "tools/install/bin/install.sh",
                     "plugin/Server/DedicatedServer.dll", "release/notes.txt", "assets/crew.save"):
            self.assertFalse(release.project_source(name), name)
        for name in ("engine/src/sparse.metal", "engine/vendor/azoth/core/platform/darwin/amx.hpp", "tools/ci/build.py", "plugin/Client/FlyBrainTrauma.Client.csproj",
                     "assets/malecns-v1.0.fbg.gz", "tools/bench/FrameRecorder.cs", "release/licenses/CCMath.txt"):
            self.assertTrue(release.project_source(name), name)

    def test_source_readme_and_licenses(self):
        self.assertTrue(release.project_source("README.md"))
        self.assertTrue(release.project_source("release/NOTICE"))
        self.assertTrue(release.project_source("assets/dependencies/googletest.tar.gz"))

        for name in ("assets/dependencies/.git/config", "assets/dependencies/other.tar.gz", "assets/dependencies/README.md"):
            self.assertFalse(release.project_source(name), name)

    def test_git_sources_exact_blobs(self):
        digest = b"a" * 64
        listing = b"100644 blob " + digest + b"\tLICENSE\0"
        with patch.object(release, "git", return_value=listing), \
                patch.object(release.subprocess, "check_output", return_value=digest + b" blob 4\nA\0B\n\n") as call:
            files = release.git_sources(Path("."), "a" * 64, release.project_source)
        self.assertEqual(call.call_args.kwargs["input"], digest + b"\n")
        self.assertEqual(files, {"LICENSE": b"A\0B\n"})
        with patch.object(release, "git", return_value=listing.replace(b"100644", b"120000")), self.assertRaises(ValueError):
            release.git_sources(Path("."), "a" * 64, release.project_source)

        with patch.object(release, "git", return_value=listing.replace(digest, b"a" * 40)), self.assertRaisesRegex(ValueError, "SHA-256"):
            release.git_sources(Path("."), "a" * 64, release.project_source)

    def test_source_archives_must_match_their_pins(self):
        names = ["assets/malecns-v1.0.fbg.gz", *release.bootstrap.DEPENDENCIES]
        files = {name: (release.ROOT / name).read_bytes() for name in names}
        release.verify_source_assets(files)

        for name in names:
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "Wrong source archive"):
                release.verify_source_assets(files | {name: b"changed"})

    def test_wrong_checkout_rejected(self):
        with patch.object(release, "git", return_value=b"b" * 64), self.assertRaises(ValueError):
            release.source_files("0.1.7", "a" * 64, False)


def fixture_source(*args):
    files = {"LICENSE": b"license", "source.json": b"{}"}
    return files | {"SHA256SUMS": package.checksum(files)}


class BundleTests(PackageFixture):
    def setUp(self):
        super().setUp()
        self.input = self.root / "packages"
        self.input.mkdir()
        self.target = self.evidence["target"]
        self.stem = f"FlyBrainTrauma-v{self.version}-{self.target}"
        self.args = argparse.Namespace(version="v" + self.version, input=self.input, out=self.out,
                                       revision="a" * 64, digest=None, verify_only=False,
                                       local=False, expected_targets=self.target)
        self.enterContext(patch.object(release, "changes", return_value="Initial release."))
        self.enterContext(patch.object(release, "source_files", side_effect=fixture_source))

    def binary(self, **changes):
        build = self.stage() | {"local": False, "revision": self.args.revision}
        with patch.object(package, "verify_native"):
            files = package.mod_files(self.source, build)
        return package.archive(self.input, self.stem, files | package.documents(build), build | changes)

    def verify(self, digest):
        args = vars(self.args) | {"input": self.out, "out": None, "verify_only": True, "digest": digest}
        return release.run(argparse.Namespace(**args))

    def test_workshop_skips_smoke_and_records_skipped_suites(self):
        self.stage()
        for key in ("ctest", "dotnet", "validation", "hardware", "replay"):
            del self.evidence[key]

        self.evidence["tests"] = "skipped"
        self.evidence_file()
        with patch.object(package, "verify_native") as inspect, patch.object(package, "smoke") as smoke:
            package.assemble(self.source, self.version, self.args.revision, self.input, False, skip_tests=True)

        inspect.assert_called_once()
        smoke.assert_not_called()
        digest = release.run(self.args, skip_tests=True)
        self.assertIn("| Skipped | Skipped |", (self.out / "RELEASE.md").read_text())
        args = vars(self.args) | {"input": self.out, "out": None, "verify_only": True, "digest": digest}
        self.assertEqual(release.run(argparse.Namespace(**args), skip_tests=True), digest)

        with self.assertRaises(ValueError):
            self.verify(digest)

    def test_bundle_and_review_are_reproducible(self):
        self.binary()
        digest = release.run(self.args)
        self.assertEqual(digest, install.sha256(self.out / "SHA256SUMS"))
        self.assertEqual(digest, self.verify(digest))
        self.assertIn(self.target, (self.out / "RELEASE.md").read_text())
        second = argparse.Namespace(**(vars(self.args) | {"out": self.root / "repeat"}))
        self.assertEqual(release.run(second), digest)
        with self.assertRaises(ValueError):
            self.verify("0" * 64)
        with (self.out / "RELEASE.md").open("ab") as notes:
            notes.write(b"changed")
        with self.assertRaises(ValueError):
            self.verify(digest)

    def test_missing_target(self):
        self.binary()
        self.args.expected_targets = ",".join(release.bootstrap.TARGETS)
        with self.assertRaises(ValueError):
            release.run(self.args)
        self.assertEqual(list(self.out.iterdir()), [])

    def test_missing_symbols(self):
        self.evidence["symbols"] = ["FlyBrainTrauma.pdb"]
        self.binary()
        with self.assertRaises(ValueError):
            release.run(self.args)

    def test_uncommitted_never_accepted_for_release(self):
        self.binary(local=True, revision="uncommitted")
        with self.assertRaises(ValueError):
            release.run(self.args)
        self.args.revision = "uncommitted"
        with self.assertRaises(ValueError):
            release.run(self.args)

    def test_sha1_revision_rejected(self):
        self.args.revision = "b" * 40
        self.binary()
        with self.assertRaisesRegex(ValueError, "SHA-256"):
            release.run(self.args)

    def test_other_revision(self):
        self.binary(revision="b" * 64)
        with self.assertRaises(ValueError):
            release.run(self.args)

    def test_bad_manifest_and_unsafe_names(self):
        for name in ("../bad", "regular"):
            path = self.root / (name.split("/")[-1] + ".tar.gz")
            release.source_archive(path, {name: b"invalid", "SHA256SUMS": b"corrupt"})
            with self.assertRaises((ValueError, install.InstallError)):
                release.read_archive(path)

    def test_hip_without_gpu_validation(self):
        self.evidence["validation"]["auto"]["fallback"] = 2
        build = {"game_version": "1.15.41.0", "backend": "hip", "evidence": self.evidence}
        notes = release.notes(self.version, self.args.revision, False, {"linux-x64-hip": build})
        self.assertIn(b"CPU fallback only, GPU unverified", notes)
        self.assertIn(b"HIP 6 runtime", notes)


if __name__ == "__main__":
    unittest.main()
