import hashlib
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

import immutable
from immutable import release


class ImmutableTests(unittest.TestCase):
    def setUp(self):
        self.folder = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.tag = "v0.1.7+rev.2"
        self.repo = "team/FlyBrainTrauma"
        self.sha = "c" * 64
        self.endpoint = f"repos/{self.repo}/releases"
        self.notes = "# FlyBrainTrauma v0.1.7+rev.2\n"
        (self.folder / "RELEASE.md").write_bytes(self.notes.encode())
        (self.folder / f"FlyBrainTrauma-{self.tag}-macos-x64.zip").write_bytes(b"package")
        checksums = release.manifest(self.folder)
        digest = hashlib.sha256(checksums).hexdigest()
        (self.folder / "SHA256SUMS").write_bytes(checksums)
        (self.folder / "REVIEW.sha256").write_bytes(f"{digest}  SHA256SUMS\n".encode())
        self.enterContext(patch.dict(os.environ, dict(GITHUB_REPOSITORY=self.repo, GITHUB_SHA=self.sha,
                               VERSION=self.tag[1:], DIGEST=digest), clear=True))
        self.entry = dict(tag_name=self.tag, name="FlyBrainTrauma " + self.tag, body=self.notes, draft=True,
                          prerelease=False, immutable=False, assets=[])
        self.exists = False
        self.enabled = True
        self.uploads = []
        self.published = 0
        self.gh = self.enterContext(patch.object(immutable, "command", side_effect=self.reply))

    def reply(self, *args):
        self.assertEqual(args[0], "gh")
        if args[1:] == ("api", f"repos/{self.repo}/immutable-releases"):
            return json.dumps({"enabled": self.enabled})
        if args[1:] == ("api", f"repos/{self.repo}/commits/refs/tags/{self.tag}", "--jq", ".sha"):
            return self.sha
        if args[1:4] == ("api", "--paginate", self.endpoint):
            self.assertIn(self.tag, args[-1])
            return "27" if self.exists else ""
        if args[1:3] == ("api", self.endpoint):
            self.assertFalse(self.exists)
            self.assertIn("draft=true", args)
            self.assertIn("tag_name=" + self.tag, args)
            self.assertIn("target_commitish=" + self.sha, args)
            self.assertIn("body=@" + str(self.folder / "RELEASE.md"), args)
            self.exists = True
            return "27"
        if args[1:] == ("api", self.endpoint + "/27"):
            return json.dumps(self.entry)
        if args[1:6] == ("release", "upload", self.tag, "--repo", self.repo):
            self.assertTrue(self.entry["draft"])
            for path in map(Path, args[6:]):
                self.uploads.append(path.name)
                self.entry["assets"].append(self.asset(path))
            return ""
        if args[1:] == ("api", self.endpoint + "/27", "--method", "PATCH", "-F", "draft=false", "--silent"):
            self.published += 1
            self.entry.update(draft=False, immutable=self.enabled)
            return ""
        self.fail(args)

    def asset(self, path):
        return dict(name=path.name, state="uploaded", size=path.stat().st_size,
                    digest="sha256:" + hashlib.sha256(path.read_bytes()).hexdigest())

    def test_settings_require_token_and_enabled_repository(self):
        with self.assertRaisesRegex(ValueError, "RELEASE_SETTINGS_TOKEN"):
            immutable.check()
        self.gh.assert_not_called()
        os.environ["GH_TOKEN"] = "read"
        immutable.check()
        self.enabled = False
        with self.assertRaisesRegex(ValueError, "Enable immutable"):
            immutable.check()

    def test_draft_upload_publish_and_retry(self):
        immutable.publish(self.folder)
        immutable.publish(self.folder)
        self.assertEqual(self.uploads, sorted(path.name for path in self.folder.iterdir()))
        self.assertEqual(self.published, 1)
        self.assertTrue(self.entry["immutable"])

    def test_resume_draft_skips_matching_assets(self):
        self.exists = True
        self.entry["assets"] = [self.asset(self.folder / "RELEASE.md")]
        immutable.publish(self.folder)
        self.assertNotIn("RELEASE.md", self.uploads)
        self.assertEqual(self.published, 1)

    def test_reject_main_and_changed_bundle_before_github(self):
        for changes in (dict(VERSION="0.1.7-main.1"), dict(VERSION=self.tag), dict(DIGEST="d" * 64)):
            with patch.dict(os.environ, changes), self.assertRaises(ValueError):
                immutable.publish(self.folder)
        self.gh.assert_not_called()

    def test_reject_moved_tag_and_conflicts(self):
        self.exists = True
        with patch.object(self, "sha", "a" * 64), self.assertRaisesRegex(ValueError, "reviewed commit"):
            immutable.publish(self.folder)
        asset = self.asset(self.folder / "RELEASE.md")
        for changes in (dict(body="edited"), dict(name="edited"), dict(prerelease=True), dict(tag_name="v0.1.7"),
                        dict(draft=False), dict(assets=[asset, asset]), dict(assets=[asset | {"state": "open"}]),
                        dict(assets=[asset | {"size": 1}]), dict(assets=[asset | {"digest": "changed"}])):
            with self.subTest(changes=changes), patch.dict(self.entry, changes), self.assertRaises(ValueError):
                immutable.publish(self.folder)
        self.assertEqual(self.uploads, [])
        self.assertEqual(self.published, 0)

    def test_missing_immutability_confirmation_stops_steam(self):
        self.enabled = False
        with self.assertRaisesRegex(ValueError, "did not confirm"):
            immutable.publish(self.folder)


if __name__ == "__main__":
    unittest.main()
