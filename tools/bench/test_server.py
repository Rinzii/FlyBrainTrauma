import io
import json
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

import check_ladder
import server


START = "Server started\nLevel seed: OhihFS9g\nRound started.\n"
SEAL = "FBT measurement sealed 3 ticks, 1 bodies\n"
ENDING = "Ending the round...\n"
ENDED = "Round ended.\n"


class ServerTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.folder = Path(scratch.name)
        self.enterContext(redirect_stdout(io.StringIO()))
        self.enterContext(patch.object(server.platform, "platform", return_value="macOS"))
        self.spawn = self.enterContext(patch.object(server.subprocess, "Popen"))
        self.child = self.spawn.return_value
        self.child.pid = 72
        self.child.poll.return_value = None
        self.child.wait.return_value = 0
        self.ps = self.enterContext(patch.object(server.subprocess, "run"))
        self.ps.return_value.stdout = "95.0 128 0:00.1"
        self.clock = 0
        self.commands = []
        self.enterContext(patch.object(server, "stage", side_effect=self.stage))
        self.enterContext(patch.object(server.time, "monotonic", side_effect=lambda: self.clock))
        self.enterContext(patch.object(server.select, "select", side_effect=self.poll))
        self.enterContext(patch.object(server.os, "read", side_effect=self.read))
        self.enterContext(patch.object(server.os, "write", side_effect=self.write))

    def stage(self, case, template, packages, bodies):
        case.mkdir()
        (case / "DedicatedServer.dll").write_bytes(b"probe")

    def poll(self, readers, writers, errors, timeout):
        if self.events and isinstance(self.events[0], int):
            self.clock += self.events.pop(0)
            return [], [], []
        return readers, [], []

    def read(self, fd, count):
        self.clock += 1
        return self.events.pop(0).encode() if self.events else b""

    def write(self, fd, message):
        self.commands.append((self.clock, message.decode().strip()))
        return len(message)

    def trial(self, *options, events=(START, SEAL, ENDING, ENDED), samples="tick\n1\n2\n3\n", mode="timer"):
        self.events = list(events)
        args = server.parser().parse_args([str(self.folder), "--template", "template", "--harness", "meter",
                                           "--package", "package", "--mode", mode, "--bodies", "1",
                                           "--ticks", "2", "--warm", "1", *options])
        if samples is not None:
            (self.folder / "frames.csv").write_text(samples)
        server.run(self.folder, args)

    @property
    def report(self):
        return json.loads((self.folder / "run.json").read_text())

    def test_normal_shutdown_waits_for_round_end(self):
        self.trial("--backend", "cpu", mode="off")
        self.assertEqual(self.commands[1:], [(1, "fbt learning off"), (2, "endround"), (4, "quit")])
        self.assertIn("fbt auto on", self.commands[0][1])
        self.assertEqual(self.spawn.call_args.kwargs["env"]["FBT_BACKEND"], "cpu")
        self.assertEqual(self.report["errors"], [])
        self.assertEqual(self.report["elapsed"], 1)

    def test_active_quit_on_crew_seal(self):
        self.trial("--quit-active", "--backend", "metal", mode="on",
                   events=(START, "FBT measurement sea", "led 2 crew ticks complete\n"), samples="tick,actor\n1,7\n2,7\n")
        self.assertEqual(self.commands[1:], [(3, "quit")])
        self.assertFalse(self.report["round_ended"])
        self.assertEqual(self.spawn.call_args.kwargs["env"]["FBT_BACKEND"], "metal")

    def test_zero_keeps_flies_off_the_crew(self):
        self.trial(mode="zero")
        self.assertIn("fbt auto off", self.commands[0][1])

    def test_vanilla_uses_natural_round_end(self):
        self.trial(events=(START, ENDING, ENDED), mode="vanilla", samples=None)
        self.assertNotIn("fbt", self.commands[0][1])
        self.assertEqual(self.commands[1:], [(3, "quit")])
        self.assertEqual(self.report["elapsed"], 1)

    def test_timed_vanilla_round(self):
        self.trial("--vanilla-seconds", "9", "--quit-delay", "3", events=(START, 9, ENDING, ENDED, 3),
                   mode="vanilla", samples=None)
        self.assertEqual(self.commands[1:], [(10, "endround"), (15, "quit")])
        self.assertFalse(self.report["forced"])
        self.assertEqual(self.report["elapsed"], 9)

    def test_timed_vanilla_active_quit(self):
        self.trial("--vanilla-seconds", "9", "--quit-active", events=(START, 9), mode="vanilla", samples=None)
        self.assertEqual(self.commands[1:], [(10, "quit")])
        self.assertFalse(self.report["forced"])
        self.assertEqual(self.report["elapsed"], 9)

    def test_active_quit_misses_round(self):
        with self.assertRaisesRegex(RuntimeError, "before active quit"):
            self.trial("--quit-active", events=(START, ENDING, SEAL, ENDED))

    def test_missing_final_crew_actor(self):
        with self.assertRaisesRegex(RuntimeError, "incomplete measurement"):
            self.trial("--bodies", "2", events=(START, "FBT measurement sealed 2 crew ticks complete\n", ENDED),
                       samples="tick,actor\n1,7\n1,8\n2,7\n")

    def test_missing_capture(self):
        with self.assertRaisesRegex(RuntimeError, "missing capture"):
            self.trial("--capture")

    def test_seed_mismatch(self):
        with self.assertRaisesRegex(RuntimeError, "seed"):
            self.trial("--seed", "Ecl8tl2i")

    def test_drain_exit_output_without_reissuing_quit(self):
        self.child.poll.side_effect = [None, None, None, 0, 0]
        self.trial(events=(START, SEAL, ENDED, "exit diagnostics\n"))
        self.assertEqual(self.report["shutdown"], ["endround", "quit"])
        self.assertTrue((self.folder / "server.log").read_text().endswith("exit diagnostics\n"))

    def test_spawn_failure(self):
        self.spawn.side_effect = FileNotFoundError("server")
        with self.assertRaises(FileNotFoundError):
            self.trial()

    def test_ladder_uses_ticks_without_warmup(self):
        self.trial("--backend", "hip", events=(START, "FBT measurement sealed 2 ladder ticks\n", ENDED),
                   samples="tick\n1\n2\n")
        self.assertEqual(self.spawn.call_args.kwargs["env"]["FBT_BACKEND"], "hip")

    def test_crash_after_complete_ladder_measurement(self):
        self.child.wait.return_value = -11
        with self.assertRaisesRegex(RuntimeError, "server exit -11"):
            self.trial("--backend", "auto", events=(START, "FBT measurement sealed 2 ladder ticks\n", ENDED),
                       samples="tick\n1\n2\n")
        self.assertEqual(self.report["exit"], -11)
        self.assertEqual(self.report["shutdown"], ["endround", "quit"])
        self.assertTrue(self.report["round_ended"])
        self.assertFalse(self.report["forced"])
        self.assertEqual(self.spawn.call_args.kwargs["env"]["FBT_BACKEND"], "auto")

    def test_missing_seal(self):
        with self.assertRaisesRegex(RuntimeError, "no seal"):
            self.trial(events=(START, ENDING, ENDED))
        self.assertEqual(self.report["shutdown"], ["quit"])

    def test_missing_frames(self):
        with self.assertRaisesRegex(RuntimeError, "incomplete measurement"):
            self.trial(samples=None)

    def test_incomplete_frames(self):
        with self.assertRaisesRegex(RuntimeError, "incomplete measurement"):
            self.trial(samples="tick\n1\n2\n")

    def test_failed_crew_measurement(self):
        with self.assertRaisesRegex(RuntimeError, "2 crew ticks failed"):
            self.trial(events=(START, "FBT measurement sealed 2 crew ticks failed\n", ENDED))

    def test_premature_meter_seal(self):
        with self.assertRaisesRegex(RuntimeError, "incomplete measurement"):
            self.trial(events=(START, ENDING, "FBT measurement sealed 1 ticks, 1 bodies\n", ENDED),
                       samples="tick\n1\n")
        self.assertEqual(self.report["shutdown"], ["quit"])

    def test_startup_timeout(self):
        with self.assertRaisesRegex(RuntimeError, "startup timed out"):
            self.trial(events=(96,))
        self.assertTrue(self.report["forced"])
        self.assertEqual(self.report["shutdown"], ["quit"])

    def test_measurement_timeout_despite_late_seal(self):
        with self.assertRaisesRegex(RuntimeError, "measurement timed out"):
            self.trial(events=(START, 181, SEAL, ENDED))
        self.assertTrue(self.report["forced"])
        self.assertEqual(self.report["shutdown"], ["endround", "quit"])

    def test_memory_limit(self):
        self.ps.return_value.stdout = "91.7 2048 0:00.1"
        with self.assertRaisesRegex(RuntimeError, "RSS exceeded"):
            self.trial("--max-rss-mib", "1")
        self.assertTrue(self.report["forced"])
        self.assertEqual(self.commands, [(0, "quit")])

    def test_missing_round_end_timeout(self):
        with self.assertRaisesRegex(RuntimeError, "endround timed out"):
            self.trial(events=(START, SEAL, ENDING, 41))
        self.assertTrue(self.report["forced"])
        self.assertFalse(self.report["round_ended"])
        self.assertEqual(self.report["shutdown"], ["endround", "quit"])

    def test_terminate_marks_forced_even_if_exit_zero(self):
        with self.assertRaisesRegex(RuntimeError, "quit timed out"):
            self.trial(events=(START, SEAL, ENDED, 41))
        self.child.terminate.assert_called_once()
        self.assertTrue(self.report["forced"])

    def test_kill_when_wait_times_out(self):
        self.child.wait.side_effect = [subprocess.TimeoutExpired("server", 15), -9]
        with self.assertRaisesRegex(RuntimeError, "sent kill"):
            self.trial()
        self.child.kill.assert_called_once()
        self.assertTrue(self.report["forced"])
        self.assertEqual(self.report["exit"], -9)

    def test_exit_before_quit(self):
        with self.assertRaisesRegex(RuntimeError, "before quit"):
            self.trial(events=(START, SEAL))


class LadderTests(unittest.TestCase):
    def check(self, activity, exit_code=0, marker="FBT measurement sealed 61 ladder ticks"):
        with tempfile.TemporaryDirectory() as scratch, redirect_stdout(io.StringIO()):
            folder = Path(scratch)
            trial = dict(exit=exit_code, forced=False, ticks=61, binding_lines=1)
            (folder / "run.json").write_text(json.dumps(trial))
            (folder / "server.log").write_text(marker + "\n")
            with (folder / "frames.csv").open("w") as stream:
                stream.write("tick,hull,target,goal,climbing,feet,floor,ground,activity\n")
                stream.write("1,2,2,2,True,-45,0,False,go to\n")
                for tick in range(2, 62):
                    stream.write(f"{tick},2,2,2,False,-2,-1,True,{activity}\n")
            check_ladder.check(folder)

    def test_legacy_and_current_inspection(self):
        self.check("visiting")
        self.check("Inspect")

    def test_other_activity_does_not_count(self):
        with self.assertRaisesRegex(ValueError, "stand and inspect"):
            self.check("Check")

    def test_missing_seal(self):
        with self.assertRaisesRegex(ValueError, "one-brain run"):
            self.check("Inspect", marker="Round ended.")

    def test_exit_failure(self):
        with self.assertRaisesRegex(RuntimeError, "-11"):
            self.check("Inspect", exit_code=-11)


if __name__ == "__main__":
    unittest.main()
