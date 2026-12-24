import base64
import contextlib
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

import steam


class SteamTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.mod = self.root / "Workshop files"
        self.mod.mkdir()
        (self.mod / "filelist.xml").write_text('<contentpackage name="FlyBrainTrauma" modversion="0.1.7.2"/>')
        self.item = "3248651076"
        self.entry = {"result": 1, "publishedfileid": self.item, "title": "FlyBrainTrauma",
                      "consumer_app_id": 602960, "visibility": 3, "time_updated": 41}
        self.enterContext(patch.dict(os.environ, {
            "VISIBILITY": "unlisted", "CREATE": "true", "GITHUB_RUN_ATTEMPT": "1",
            "STEAM_USERNAME": "workshop_build", "STEAM_CONFIG_VDF": base64.b64encode(b"config").decode(),
            "RUNNER_TEMP": str(self.root), "GITHUB_OUTPUT": str(self.root / "output"),
        }, clear=True))
        self.enterContext(patch("steam.time.sleep"))
        self.fetch = self.enterContext(patch("steam.urllib.request.urlopen", side_effect=self.reply))
        self.enterContext(patch("steam.steamcmd", return_value=self.root / "steamcmd"))
        self.execute = self.enterContext(patch("steam.subprocess.run", side_effect=self.command))
        self.log = self.enterContext(contextlib.redirect_stdout(io.StringIO()))

    def reply(self, url, form, timeout):
        self.assertEqual(url, "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/")
        self.assertEqual(form, f"itemcount=1&publishedfileids%5B0%5D={self.item}".encode())
        return io.StringIO(json.dumps({"response": {"publishedfiledetails": [self.entry]}}))

    def command(self, args, cwd, env, stdin, stdout, stderr):
        self.assertEqual((cwd / "config/config.vdf").read_bytes(), b"config")
        self.assertFalse(any(name.startswith("STEAM_") for name in env))
        self.assertNotIn(os.environ["STEAM_CONFIG_VDF"], args)
        self.assertEqual(args[args.index("+login") + 1], "workshop_build")
        self.assertEqual(args[-1], "+quit")
        self.scratch = cwd

        if "+app_update" in args:
            self.assertEqual(args[-8:-6], ["+force_install_dir", Path(os.environ["RUNNER_TEMP"]) / "Barotrauma"])
            self.assertEqual(args[-4:-1], ["+app_update", "602960", "validate"])
            self.game.mkdir(parents=True, exist_ok=True)
            (self.game / "Barotrauma.dll").touch()
            (self.game / "DedicatedServer.dll").touch()
        else:
            self.assertEqual(args[-3], "+workshop_build_item")
            manifest = args[-2]
            self.fields = steam.install.read_vdf(manifest)["workshopitem"]
            self.assertEqual(self.fields["appid"], "602960")
            self.assertEqual(self.fields["contentfolder"], self.mod.as_posix())
            self.assertEqual(self.fields["changenote"], "FlyBrainTrauma 0.1.7.2")

            if self.fields["publishedfileid"] == "0":
                manifest.write_text(f'"WorkshopItem" {{ "PublishedFileID" "{self.item}" }}')

            self.entry.update(visibility=int(self.fields["visibility"]), time_updated=42)

        return subprocess.CompletedProcess(args, 0, stdout=b"Success. Steam output must stay private")

    def invoke(self, *args):
        with patch.object(sys, "argv", ["steam.py", *map(str, args)]):
            steam.main()

    def upload(self):
        self.invoke("publish", "--version", "0.1.7+rev.2", "--content", self.mod)

    def test_install_each_host(self):
        for platform in ("win32", "darwin", "linux"):
            with self.subTest(platform=platform), patch.object(sys, "platform", platform):
                folder = self.root / platform
                folder.mkdir()
                os.environ.update(RUNNER_TEMP=str(folder), GITHUB_OUTPUT=str(folder / "output"))
                self.game = folder / "Barotrauma"
                if platform == "darwin":
                    self.game /= "Barotrauma.app/Contents/MacOS"

                self.invoke("install")
                self.assertEqual((folder / "output").read_text(), f"game={self.game}\n")
                self.assertFalse(self.scratch.exists())

    def test_create_unlisted(self):
        self.invoke("preview", "--version", "0.1.7+rev.2")
        self.upload()
        self.assertEqual(self.fields["visibility"], "3")
        self.assertEqual(self.fields["publishedfileid"], "0")
        self.assertEqual(self.fields["title"], "FlyBrainTrauma")
        self.assertIn(self.fields["description"], self.log.getvalue())
        self.assertNotIn(self.item, self.log.getvalue())
        self.assertNotIn("Steam output", self.log.getvalue())
        self.assertFalse(self.scratch.exists())
        self.fetch.assert_called_once()

    def test_update_both_visibilities(self):
        os.environ.update(CREATE="false", STEAM_WORKSHOP_ID=self.item)
        for visibility, code in (("listed", "0"), ("unlisted", "3")):
            with self.subTest(visibility=visibility):
                self.entry["time_updated"] = 41
                os.environ["VISIBILITY"] = visibility
                self.invoke("preview", "--version", "0.1.7+rev.2")
                self.upload()
                self.assertEqual(self.fields["visibility"], code)
                self.assertEqual(self.fields["publishedfileid"], self.item)
                self.assertNotIn("title", self.fields)
                self.assertNotIn("description", self.fields)

        self.assertEqual(self.fetch.call_count, 4)

    def test_fail_before_upload(self):
        for changes in (dict(VISIBILITY="public"), dict(CREATE="yes"), dict(STEAM_USERNAME=""),
                        dict(STEAM_CONFIG_VDF=""), dict(STEAM_CONFIG_VDF="!"), dict(STEAM_CONFIG_VDF=" "),
                        dict(STEAM_WORKSHOP_ID=self.item), dict(GITHUB_RUN_ATTEMPT="2"), dict(CREATE="false"),
                        dict(CREATE="false", STEAM_WORKSHOP_ID="0"), dict(CREATE="false", STEAM_WORKSHOP_ID="+1"),
                        dict(CREATE="false", STEAM_WORKSHOP_ID=str(2**64))):
            with self.subTest(changes=changes), patch.dict(os.environ, changes), self.assertRaises(ValueError):
                self.upload()

        with self.assertRaisesRegex(ValueError, "version mismatch"):
            steam.publish(self.mod, steam.listing("0.1.7"))

        for delimiter in ('"', "\n", "\r"):
            with self.subTest(delimiter=delimiter), self.assertRaisesRegex(ValueError, "Invalid Workshop field"):
                steam.publish(self.mod, steam.listing("0.1.7+rev.2") | {"description": delimiter})

        os.environ.update(CREATE="false", STEAM_WORKSHOP_ID=self.item)
        for mismatch in (dict(title="Other"), dict(consumer_app_id=480), dict(result=9), dict(publishedfileid="42")):
            with patch.dict(self.entry, mismatch), self.assertRaisesRegex(ValueError, "existing FlyBrainTrauma"):
                self.upload()

        self.execute.assert_not_called()

    def test_missing_game_and_failed_steamcmd(self):
        self.execute.side_effect = None
        self.execute.return_value = subprocess.CompletedProcess([], 0, stdout=b"")
        with self.assertRaisesRegex(ValueError, "missing"):
            self.invoke("install")

        with self.assertRaisesRegex(ValueError, "uploaded item ID"):
            self.upload()

        for code, message in ((1, b""), (0, b"ERROR! Login failed")):
            self.execute.return_value = subprocess.CompletedProcess([], code, stdout=message)
            with self.assertRaisesRegex(ValueError, "SteamCMD workshop_build_item failed"):
                self.upload()

        self.fetch.assert_not_called()

    def test_confirmation_requires_fresh_matching_visibility(self):
        for visibility, previous in ((0, 0), (3, 41)):
            with self.assertRaisesRegex(ValueError, "could not be confirmed"):
                steam.verify(self.item, visibility, previous)

        with patch.object(steam, "details", side_effect=[TimeoutError(), {"result": 9}, self.entry]):
            steam.verify(self.item, 3, 40)


if __name__ == "__main__":
    unittest.main()
