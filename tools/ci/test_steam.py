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
        self.version = "0.1.7+rev.2"
        self.note = "FlyBrainTrauma 0.1.7.2"
        self.item = "3248651076"
        self.entry = {"result": 1, "publishedfileid": self.item, "title": "FlyBrainTrauma",
                      "consumer_app_id": 602960, "visibility": 3, "time_updated": 41}
        self.enterContext(patch.dict(os.environ, {
            "VISIBILITY": "unlisted", "CREATE": "true", "GITHUB_RUN_ATTEMPT": "1",
            "STEAM_USERNAME": "flyrelay7", "STEAM_CONFIG_VDF": base64.b64encode(b"config").decode(),
            "RUNNER_TEMP": str(self.root), "GITHUB_OUTPUT": str(self.root / "output"), "HOME": str(self.root),
        }, clear=True))
        self.sleep = self.enterContext(patch("steam.time.sleep"))
        self.fetch = self.enterContext(patch("steam.urllib.request.urlopen", side_effect=self.reply))
        self.enterContext(patch("steam.steamcmd", side_effect=lambda root: root / "steamcmd"))
        self.execute = self.enterContext(patch("steam.execute", side_effect=self.command))
        self.log = self.enterContext(contextlib.redirect_stdout(io.StringIO()))

    def reply(self, url, form, timeout):
        self.assertEqual(url, "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/")
        self.assertEqual(form, f"itemcount=1&publishedfileids%5B0%5D={self.item}".encode())
        return io.StringIO(json.dumps({"response": {"publishedfiledetails": [self.entry]}}))

    def command(self, args, env, timeout):
        cwd = args[0].parent
        self.assertEqual(env["HOME"], str(self.root if sys.platform == "win32" else cwd))

        if sys.platform == "darwin":
            settings = cwd / "Library/Application Support/Steam/config"
            self.assertFalse((cwd / "config/config.vdf").exists())
        elif sys.platform == "linux":
            settings = cwd / "Steam/config"
            self.assertFalse((cwd / "config/config.vdf").exists())
        else:
            settings = cwd / "config"

        self.assertFalse(any(name.startswith(("STEAM_", "GITHUB_", "ACTIONS_", "GH_")) for name in env))
        self.assertNotIn(os.environ["STEAM_CONFIG_VDF"], args)

        if args[1:] == ["+quit"]:
            self.assertEqual(timeout, 180)
            settings.mkdir(parents=True)
            (settings / "config.vdf").write_bytes(b"default")
            return subprocess.CompletedProcess(args, 0, stdout=b"")

        self.assertEqual(timeout, 900)
        self.assertEqual((settings / "config.vdf").read_bytes(), b"config")
        self.assertEqual(args[args.index("+login") + 1], "flyrelay7")
        self.assertEqual(args[-1], "+quit")
        self.scratch = cwd

        if "+app_update" in args:
            login = args.index("+login")
            self.assertEqual(args[login - 8:login], [
                "+@sSteamCmdForcePlatformBitness", "64", "+csecManifestDownloadTimeout", "300",
                "+DepotDownloadProgressTimeout", "300", "+force_install_dir", Path(os.environ["RUNNER_TEMP"]) / "Barotrauma",
            ])
            self.assertEqual(args[login + 2:-4], ["+app_info_update", "1", "+app_info_print", "602960"])
            self.assertEqual(args[-4:-1], ["+app_update", "602960", "validate"])
            self.game.mkdir(parents=True, exist_ok=True)
            (self.game / "Barotrauma.dll").touch()
            (self.game / "DedicatedServer.dll").touch()
        else:
            self.assertNotIn("+DepotDownloadProgressTimeout", args)
            self.assertNotIn("+app_info_update", args)
            self.assertEqual(args[-3], "+workshop_build_item")
            manifest = args[-2]
            self.fields = steam.install.read_vdf(manifest)["workshopitem"]
            self.assertEqual(self.fields["appid"], "602960")
            self.assertEqual(self.fields["contentfolder"], self.mod.as_posix())
            self.assertEqual(self.fields["changenote"], self.note)

            if self.fields["publishedfileid"] == "0":
                manifest.write_text(f'"WorkshopItem" {{ "PublishedFileID" "{self.item}" }}')

            self.entry.update(visibility=int(self.fields["visibility"]), time_updated=42)

        return subprocess.CompletedProcess(args, 0, stdout=b"Success. Steam output must stay private")

    def invoke(self, *args):
        with patch.object(sys, "argv", ["steam.py", *map(str, args)]):
            steam.main()

    def upload(self):
        self.invoke("publish", "--version", self.version, "--content", self.mod)

    def main_build(self):
        self.mod = self.root / "main"
        self.mod.mkdir()
        (self.mod / "filelist.xml").write_text('<contentpackage name="FlyBrainTrauma" modversion="0.1.7.32769"/>')
        self.version = "0.1.7-main.1"
        self.note = "FlyBrainTrauma (main) 0.1.7-main.1"
        self.entry["title"] = "FlyBrainTrauma (main)"
        os.environ["STEAM_WORKSHOP_ID"] = "3248651075"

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
        self.assertIn("STEAM_WORKSHOP_ID", self.log.getvalue())
        self.assertNotIn(self.item, self.log.getvalue())
        self.assertNotIn("Steam output", self.log.getvalue())
        self.assertFalse(self.scratch.exists())
        self.fetch.assert_called_once()

    def test_retry_details_without_repeating_publication(self):
        os.environ.update(CREATE="false", STEAM_WORKSHOP_ID=self.item)
        previous = json.dumps({"response": {"publishedfiledetails": [self.entry]}})
        current = json.dumps({"response": {"publishedfiledetails": [self.entry | {"time_updated": 42}]}})
        self.fetch.side_effect = [TimeoutError(), io.StringIO("{}"), io.StringIO(previous),
                                  io.StringIO("unavailable"), ConnectionResetError(), io.StringIO(current)]
        self.upload()
        self.assertEqual(self.fetch.call_count, 6)
        self.assertEqual(self.execute.call_count, 2)

    def test_incomplete_workshop_details_block_upload(self):
        os.environ.update(CREATE="false", STEAM_WORKSHOP_ID=self.item)
        self.fetch.side_effect = [io.StringIO('{"response":{"publishedfiledetails":[]}}') for _ in range(3)]
        with self.assertRaises(ValueError) as failure:
            self.upload()

        self.assertIn("Publication stopped", str(failure.exception))
        self.execute.assert_not_called()

    def test_update_both_visibilities(self):
        os.environ.update(CREATE="false", STEAM_WORKSHOP_ID=self.item, STEAM_MAIN_WORKSHOP_ID="3248651075")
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

    def test_release_preflight_checks_the_destination_without_uploading(self):
        self.invoke("check", "--version", self.version)
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"), self.assertRaisesRegex(ValueError, "new run"):
            self.invoke("check", "--version", self.version)
        os.environ["CREATE"] = "false"
        with self.assertRaisesRegex(ValueError, "Set STEAM_WORKSHOP_ID"):
            self.invoke("check", "--version", self.version)
        os.environ["STEAM_WORKSHOP_ID"] = self.item
        self.invoke("check", "--version", self.version)
        self.entry["title"] = "FlyBrainTrauma (main)"
        with self.assertRaisesRegex(ValueError, "existing FlyBrainTrauma"):
            self.invoke("check", "--version", self.version)
        self.execute.assert_not_called()

    def test_main_create_and_update(self):
        self.main_build()
        self.invoke("preview", "--version", self.version)
        self.assertIn("Create FlyBrainTrauma (main)", self.log.getvalue())
        self.assertIn(self.note, self.log.getvalue())
        self.upload()
        self.assertEqual(self.fields["publishedfileid"], "0")
        self.assertEqual(self.fields["visibility"], "3")
        self.assertEqual(self.fields["title"], "FlyBrainTrauma (main)")
        self.assertIn(self.fields["description"], self.log.getvalue())
        self.assertIn("STEAM_MAIN_WORKSHOP_ID", self.log.getvalue())

        os.environ.update(CREATE="false", STEAM_MAIN_WORKSHOP_ID=self.item)
        self.entry["time_updated"] = 41
        self.invoke("preview", "--version", self.version)
        self.assertIn("Update FlyBrainTrauma (main)", self.log.getvalue())
        self.assertIn("Keep the current description.", self.log.getvalue())
        self.upload()
        self.assertEqual(self.fields["publishedfileid"], self.item)
        self.assertEqual(self.fields["visibility"], "3")
        self.assertEqual(self.fields["title"], "FlyBrainTrauma (main)")
        self.assertNotIn("description", self.fields)

    def test_main_rejects_listed_and_wrong_destination(self):
        self.main_build()
        with self.assertRaises(ValueError):
            self.invoke("preview", "--version", "0.1.7-main.0")

        for changes in (dict(VISIBILITY="listed"), dict(STEAM_MAIN_WORKSHOP_ID=self.item), dict(CREATE="false"),
                        dict(CREATE="false", STEAM_MAIN_WORKSHOP_ID=self.item, STEAM_WORKSHOP_ID=self.item),
                        dict(CREATE="false", STEAM_MAIN_WORKSHOP_ID=self.item, VISIBILITY="listed")):
            with self.subTest(changes=changes), patch.dict(os.environ, changes), self.assertRaises(ValueError):
                self.upload()

        self.fetch.assert_not_called()
        os.environ.update(CREATE="false", STEAM_MAIN_WORKSHOP_ID=self.item)
        self.entry["title"] = "FlyBrainTrauma"
        with self.assertRaises(ValueError):
            self.upload()

        self.execute.assert_not_called()

    def test_main_confirmation_requires_main_title(self):
        self.main_build()
        self.entry["title"] = "FlyBrainTrauma"
        with self.assertRaises(ValueError) as failure:
            self.upload()

        self.assertIn("could not be confirmed", str(failure.exception))

    def test_fail_before_upload(self):
        for changes in (dict(VISIBILITY="public"), dict(CREATE="yes"), dict(STEAM_USERNAME=""),
                        dict(STEAM_CONFIG_VDF=""), dict(STEAM_CONFIG_VDF="!"), dict(STEAM_CONFIG_VDF=" "),
                        dict(STEAM_WORKSHOP_ID=self.item), dict(GITHUB_RUN_ATTEMPT="2"), dict(CREATE="false"),
                        dict(CREATE="false", STEAM_WORKSHOP_ID="0"), dict(CREATE="false", STEAM_WORKSHOP_ID="+1"),
                        dict(CREATE="false", STEAM_WORKSHOP_ID=str(2**64))):
            with self.subTest(changes=changes), patch.dict(os.environ, changes), self.assertRaises(ValueError):
                self.upload()

        with self.assertRaisesRegex(ValueError, "version mismatch"):
            steam.publish(self.mod, "0.1.7")

        for delimiter in ('"', "\n", "\r"):
            with self.subTest(delimiter=delimiter), self.assertRaisesRegex(ValueError, "Invalid Workshop field"):
                with patch.object(steam, "DESCRIPTION", delimiter):
                    self.upload()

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

        for code, message in ((1, b""), (0, b"ERROR! Login failed"), (8, b"ERROR! Timeout"),
                              (0, b"FAILED (Access Denied)"), (0, b"ERROR (Invalid Password)"), (0, b"Fatal Error")):
            self.execute.reset_mock()
            self.execute.side_effect = [subprocess.CompletedProcess([], 0, stdout=b""),
                                        subprocess.CompletedProcess([], code, stdout=message)]
            with self.assertRaisesRegex(ValueError, "SteamCMD workshop_build_item failed"):
                self.upload()
            self.assertEqual(self.execute.call_count, 2)

        self.fetch.assert_not_called()

    def test_windows_setup_reuses_updated_executable_after_exit_7(self):
        self.execute.side_effect = [subprocess.CompletedProcess([], code, stdout=b"") for code in (7, 0, 0)]
        with patch.object(sys, "platform", "win32"):
            steam.run(self.root, "app_update", self.root / "Barotrauma")

        initial, restart, download = [call.args[0] for call in self.execute.call_args_list]
        self.assertEqual(initial, restart)
        self.assertEqual(initial[1:], ["+quit"])
        self.assertEqual(download[0], restart[0])
        self.assertIn("+login", download)

    def test_windows_repeated_exit_7_never_reaches_login(self):
        self.execute.side_effect = None
        self.execute.return_value = subprocess.CompletedProcess([], 7, stdout=b"")
        with patch.object(sys, "platform", "win32"), self.assertRaises(ValueError) as failure:
            self.upload()

        self.assertIn("SteamCMD setup failed (exit 7)", str(failure.exception))
        self.assertEqual(self.execute.call_count, 4)
        self.assertTrue(all(call.args[0][1:] == ["+quit"] for call in self.execute.call_args_list))

    def test_setup_restarts_before_login_and_replaces_broken_install(self):
        self.execute.side_effect = [subprocess.CompletedProcess([], code, stdout=message) for code, message in (
            (42, b""), (255, b"Fatal Error: Failed to load steamconsole.dylib"), (0, b""), (0, b""))]
        steam.run(self.root, "app_update", self.root / "Barotrauma")
        restart, failed, clean, download = [call.args[0] for call in self.execute.call_args_list]
        self.assertEqual(restart, failed)
        self.assertEqual(failed[1:], ["+quit"])
        self.assertNotEqual(failed[0], clean[0])
        self.assertEqual(clean[1:], ["+quit"])
        self.assertEqual(clean[0], download[0])
        self.assertIn("+login", download)

    def test_setup_failure_never_attempts_login(self):
        self.execute.side_effect = None
        self.execute.return_value = subprocess.CompletedProcess([], 0, stdout=b"Fatal Error: broken update")
        with self.assertRaisesRegex(ValueError, "setup failed"):
            self.upload()
        self.assertEqual([call.args[0][1:] for call in self.execute.call_args_list], [["+quit"], ["+quit"]])

    def test_interrupted_download_resumes_in_place(self):
        self.execute.side_effect = [subprocess.CompletedProcess([], code, stdout=message) for code, message in (
            (0, b""), (0, b"Error! App '602960' state is 0x202 after update job."),
            (8, b"ERROR! Timeout downloading manifest"), (0, b"Success!"))]
        steam.run(self.root, "app_update", self.root / "Barotrauma")
        _, first, second, third = self.execute.call_args_list
        self.assertEqual(first, second)
        self.assertEqual(second, third)

    def test_linux_download_recovers_from_exit_5_but_rejected_login_stops(self):
        success = subprocess.CompletedProcess([], 0, stdout=b"")
        stopped = subprocess.CompletedProcess([], 5, stdout=b"Waiting for user info...OK")
        denied = subprocess.CompletedProcess([], 5, stdout=b"FAILED (Invalid Password)")
        self.execute.side_effect = [success, stopped, success, success, denied]
        with patch.object(sys, "platform", "linux"):
            steam.run(self.root, "app_update", self.root / "Barotrauma")
            self.sleep.assert_called_once_with(15)
            self.assertEqual(self.execute.call_args_list[1], self.execute.call_args_list[2])

            with tempfile.TemporaryDirectory() as scratch, self.assertRaises(ValueError) as failure:
                steam.run(Path(scratch), "app_update", self.root / "Barotrauma")

        self.assertIn("login rejected", str(failure.exception))
        self.assertEqual(self.execute.call_count, 5)

    def test_session_conflict_defers_download_but_never_repeats_upload(self):
        success = subprocess.CompletedProcess([], 0, stdout=b"")
        conflict = subprocess.CompletedProcess([], 5, stdout=b"FAILED (LogonSessionReplaced)")
        self.execute.side_effect = [success, conflict]
        self.invoke("install", "--parallel")
        self.assertEqual((self.root / "output").read_text(), "deferred=true\n")

        self.game = self.root / "Barotrauma"
        if sys.platform == "darwin":
            self.game /= "Barotrauma.app/Contents/MacOS"

        self.execute.side_effect = self.command
        self.invoke("install", "--resume")
        self.assertEqual((self.root / "output").read_text(), f"deferred=true\ngame={self.game}\n")

        self.execute.side_effect = [success, conflict]
        with self.assertRaises(ValueError):
            self.upload()

        self.sleep.assert_not_called()

    def test_setup_and_game_timeouts_retry(self):
        success = subprocess.CompletedProcess([], 0, stdout=b"")
        timeout = subprocess.TimeoutExpired(["+login", "flyrelay7"], 900, output=b"private")
        self.execute.side_effect = [timeout, success, timeout, success]
        steam.run(self.root, "app_update", self.root / "Barotrauma")
        first, second, download, retry = self.execute.call_args_list
        self.assertNotEqual(first.args[0][0], second.args[0][0])
        self.assertEqual(download, retry)
        self.assertNotIn("flyrelay7", self.log.getvalue())
        self.assertNotIn("private", self.log.getvalue())

    def test_upload_timeout_does_not_repeat_or_print_login(self):
        self.execute.side_effect = [subprocess.CompletedProcess([], 0, stdout=b""),
                                    subprocess.TimeoutExpired(["+login", "flyrelay7"], 900, output=b"private")]
        with self.assertRaises(ValueError) as failure:
            self.upload()

        self.assertIn("Check your Workshop items", str(failure.exception))
        self.assertNotIn("flyrelay7", str(failure.exception) + self.log.getvalue())
        self.assertNotIn("private", str(failure.exception) + self.log.getvalue())
        self.assertEqual(self.execute.call_count, 2)

    def test_only_retry_transient_download_failures(self):
        settings = b'"csecManifestDownloadTimeout" = "300"\r\n"DepotDownloadProgressTimeout" = "300"\r\n'
        for message, reason, attempts in (
            (b"ERROR (Invalid Password)", "STEAM_CONFIG_VDF", 1),
            (b"FAILED (Steam Guard)", "STEAM_CONFIG_VDF", 1),
            (b"Logging in user... FAILED", "login did not complete", 1),
            (b"ERROR! Access Denied", "denied access", 1),
            (b"ERROR! No subscription", "license", 1),
            (b"ERROR! Disk write failure", "drive", 1),
            (b"ERROR! App '602960' state is 0x6 after update job.", "0x6", 1),
            (b"ERROR! App '602960' state is 0x602 after update job.", "0x602", 3),
            (b"ERROR! Timeout", "interrupted", 3),
            (b"ERROR! No Connection", "interrupted", 3),
            (b"ERROR! Missing configuration", "depot configuration", 3),
            (b"ERROR! Invalid platform", "matching Barotrauma depot", 1),
            (b"FAILED (Rate Limit Exceeded)", "rate limited", 1),
            (b"ERROR! Waiting for user info...OK", "did not complete the command", 1),
        ):
            with self.subTest(message=message), tempfile.TemporaryDirectory() as scratch:
                self.execute.reset_mock()
                self.execute.side_effect = [subprocess.CompletedProcess([], 0, stdout=b"")] + [
                    subprocess.CompletedProcess([], 8, stdout=settings + b"flyrelay7 private text " + message)] * 3
                with self.assertRaisesRegex(ValueError, reason) as error:
                    steam.run(Path(scratch), "app_update", self.root / "Barotrauma")
                self.assertIn("exit 8", str(error.exception))
                self.assertNotIn("private text", str(error.exception) + self.log.getvalue())
                self.assertNotIn("flyrelay7", str(error.exception) + self.log.getvalue())
                self.assertEqual(self.execute.call_count, 1 + attempts)

    def test_only_use_current_game_errors_from_content_log(self):
        log = self.root / "content_log.txt"
        log.write_bytes(b"AppID 602960 update canceled : Timeout\n")
        offset = log.stat().st_size
        with log.open("ab") as stream:
            stream.write(b"AppID 602960 scheduler finished : removed from schedule (result Not enough disk space)\n"
                         b"AppID 1007 update canceled : Timeout\n")
        reason, retry = steam.failure(b"error!", log, offset, 8)
        self.assertIn("drive", reason)
        self.assertFalse(retry)
        self.assertFalse(steam.failure(b"error!", log, log.stat().st_size, 8)[1])

        with log.open("ab") as stream:
            stream.write(b"AppID 602960 update canceled : Timeout\n")
        self.assertTrue(steam.failure(b"error!", log, offset, 8)[1])

    def test_confirmation_requires_fresh_matching_visibility(self):
        for visibility, previous in ((0, 0), (3, 41)):
            with self.assertRaisesRegex(ValueError, "could not be confirmed"):
                steam.verify(self.item, visibility, previous, steam.TITLE, self.note)

        with patch.object(steam, "details", side_effect=[TimeoutError(), {"result": 9}, self.entry]):
            self.assertTrue(steam.verify(self.item, 3, 40, steam.TITLE, self.note))

    def test_unlisted_update_with_missing_api_details(self):
        self.main_build()
        os.environ.update(CREATE="false", STEAM_MAIN_WORKSHOP_ID=self.item)
        missing = {"publishedfileid": self.item, "result": 9}
        page = (f'<a data-appid="602960"></a><div class="workshopItemTitle">{steam.MAIN_TITLE}</div>'
                f'<a class="sectionTab description" href="https://steamcommunity.com/sharedfiles/filedetails/?id={self.item}"></a>'
                '<div class="detailBox changeLogCtn"><p id="41">Earlier build</p></div>')
        updated = page.replace('id="41"', 'id="42"').replace("Earlier build", self.note)
        self.fetch.side_effect = [io.BytesIO(page.encode()), io.BytesIO(page.encode()), io.BytesIO(updated.encode())]
        with patch.object(steam, "details", return_value=missing):
            self.upload()

        self.assertEqual(self.fields["publishedfileid"], self.item)
        self.assertEqual(self.execute.call_count, 2)
        self.assertIn("Steam omitted visibility", self.log.getvalue())
        self.assertNotIn(self.item, self.log.getvalue())

    def test_change_notes_cannot_override_visibility_or_confirm_a_stale_build(self):
        missing = {"publishedfileid": self.item, "result": 9}
        listed = self.entry | {"visibility": 0, "time_updated": 42}
        for entry, visibility, change in ((missing, 0, (42, self.note)), (missing, 3, (41, self.note)),
                                          (missing, 3, (42, "Earlier build")), (listed, 3, (42, self.note))):
            with self.subTest(entry=entry, visibility=visibility, change=change), \
                    patch.object(steam, "details", return_value=entry), \
                    patch.object(steam, "latest_change", return_value=change) as latest, \
                    self.assertRaisesRegex(ValueError, "could not be confirmed"):
                steam.verify(self.item, visibility, 41, steam.TITLE, self.note)

            if visibility == 0 or entry == listed:
                latest.assert_not_called()


if __name__ == "__main__":
    unittest.main()
