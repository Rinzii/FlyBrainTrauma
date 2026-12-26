import hashlib
import io
import json
import os
import sys
import tempfile
import unittest
from contextlib import redirect_stderr
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

import build


def validation(backend=1, fallback=0, dispatches=0, lost=0):
    return (f"candidate backend={backend} fallback={fallback} device=hidden device"
            f" spikes=417 pairings=6 dispatches={dispatches}\nmatrix backend={backend} spike_counts=exact\nPASS canonical=exact lost_steps={lost}\n")


class BuildTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory()
        self.addCleanup(self.scratch.cleanup)
        self.root = Path(self.scratch.name).resolve()
        self.graph = self.root / "input.fbg"
        self.graph.write_bytes(b"graph")
        self.args = ["--out", str(self.root), "--graph", str(self.graph)]
        self.run_command = self.enterContext(patch.object(build, "run"))

    def test_platforms(self):
        self.assertEqual({target: build.platform_for(target) for target in build.bootstrap.TARGETS},
                         {"macos-arm64": "mac-arm64", "macos-x64": "mac",
                          "linux-x64-cpu": "linux", "linux-x64-hip": "linux",
                          "windows-x64-cpu": "windows", "windows-x64-hip": "windows"})

    def test_reject_incompatible_inputs_before_build(self):
        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            build.main([*self.args, "--target", "macos-x64", "--skip-tests"])

        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            build.main([*self.args, "--target", "macos-x64", "--game-dir", str(self.root), "--skip-tests", "--hardware"])

        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            build.main([*self.args, "--target", "macos-arm64", "--mac-x64-references"])

        with self.assertRaisesRegex(build.game_runtime.GameError, "only for the Mac ARM64"):
            build.main([*self.args, "--target", "linux-x64-cpu", "--mac-x64-references", "--game-dir", str(self.root)])

        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            build.main([*self.args, "--target", "linux-x64-cpu", "--hardware"])
        with self.assertRaises(build.game_runtime.GameError):
            build.main([*self.args, "--target", "macos-arm64", "--game-dir", str(self.root)])
        with self.assertRaises(ValueError):
            build.main([*self.args, "--target", "macos-x64"])
        self.run_command.assert_not_called()
        self.assertEqual(list(self.root.iterdir()), [self.graph])

    def test_default_graph_is_provisioned(self):
        with patch.object(build.bootstrap, "graph", return_value=build.bootstrap.GRAPH) as graph, \
                patch.object(build, "native_build", side_effect=RuntimeError) as native:
            with self.assertRaises(RuntimeError):
                build.main(["--out", str(self.root), "--target", "linux-x64-cpu"])
            graph.assert_called_once_with()
            native.assert_called_once_with(self.root / "linux-x64-cpu", "linux-x64-cpu", build.bootstrap.GRAPH,
                                           skip_tests=False)

    def test_no_stale_or_partial_evidence(self):
        target = "windows-x64-hip"
        directory = self.root / target
        digest = hashlib.sha256(self.graph.read_bytes()).hexdigest()
        with patch.object(build.bootstrap, "GRAPH_SHA256", digest), \
                patch.object(build, "native_build", side_effect=RuntimeError) as native:
            with self.assertRaises(RuntimeError):
                build.main([*self.args, "--target", target])
            native.assert_called_once_with(directory, target, directory / build.bootstrap.GRAPH.name, skip_tests=False)
            self.assertFalse((directory / "evidence.json").exists())
            with self.assertRaises(FileExistsError):
                build.main([*self.args, "--target", target])

    def test_workshop_build_only_compiles_the_library_and_plugins(self):
        target = "macos-arm64"
        directory = self.root / target
        game = self.root / "Barotrauma"
        digest = hashlib.sha256(self.graph.read_bytes()).hexdigest()
        with patch.object(build.bootstrap, "GRAPH_SHA256", digest), \
                patch.object(build.bootstrap, "configure", return_value=[]), \
                patch.object(build.game_runtime, "verify") as verify, \
                patch.object(build.game_runtime, "check_native") as check_native, \
                patch.object(build.package, "sha256", return_value="a" * 64), \
                patch.object(build.package, "assemble") as assemble:
            build.main([*self.args, "--target", target, "--game-dir", str(game), "--mac-x64-references", "--skip-tests"])

        verify.assert_called_once_with(game, "mac", "1.15.41.0")
        check_native.assert_called_once_with(directory / "native/engine/libfbt.dylib", "mac-arm64")
        assemble.assert_called_once()
        calls = [call.args for call in self.run_command.call_args_list]
        self.assertEqual([args[:2] for args in calls],
                         [("cmake", "-S"), ("cmake", "--build"), ("dotnet", "build"), ("dotnet", "build")])
        self.assertEqual(calls[1][-2:], ("--target", "fbt"))
        self.assertEqual([args[2] for args in calls[2:]], [build.ROOT / "plugin/Server", build.ROOT / "plugin/Client"])

        evidence = json.loads((directory / "evidence.json").read_bytes())
        self.assertEqual(evidence, {
            "target": target, "platform": "mac-arm64", "game_platform": "mac", "game": "1.15.41.0",
            "graph_sha256": digest, "native_sha256": "a" * 64, "backend": "metal",
            "tests": "skipped", "symbols": [], "mods": True,
        })

    def test_ctest_requires_every_case(self):
        report = self.root / "ctest.xml"
        report.write_text('<testsuite><testcase status="notrun"/></testsuite>')
        with self.assertRaises(ValueError):
            build.ctest(self.root)

        report.write_text('<testsuite><testcase name="Abi.Layout" status="run"/><testcase name="Amx.Same" status="notrun"/></testsuite>')
        self.assertEqual(build.ctest(self.root), 1)

    def test_dotnet_requires_nonempty_passing_suite(self):
        reports = self.root / "test-results"
        reports.mkdir()
        (reports / "normal.trx").write_text('<TestRun><Counters total="0" passed="0"/></TestRun>')
        with self.assertRaises(ValueError):
            build.dotnet_tests(self.root, self.graph, self.root / "libfbt.dylib", "mac-arm64")
        self.assertIn("RunConfiguration.TargetPlatform=arm64", self.run_command.call_args.args)

    def test_replay_requires_all_steps_commands_and_snapshots(self):
        serial = "serial,live,2,12,400,114,91,92,1,0.2"
        for number, change in enumerate(("399,114,91,92", "400,115,91,92", "400,114,93,92", "400,114,91,93")):
            directory = self.root / str(number)
            directory.mkdir()
            self.run_command.side_effect = [serial, f"pool,live,2,12,{change},2,0.1"]
            with self.assertRaises(ValueError):
                build.replay(directory, self.graph, Path("fbt_replay"))

    def test_hip_fallback_without_hardware(self):
        for fallback in (2, 3):
            self.run_command.side_effect = [validation(), validation(fallback=fallback)]
            stats = build.validate(Path("fbt_validate"), self.graph, "hip", False)
            self.assertEqual(set(stats), {"cpu", "auto"})
            self.assertEqual(stats["auto"]["fallback"], fallback)
            self.assertNotIn("hidden device", json.dumps(stats))
            self.assertIn("--auto", self.run_command.call_args.args)
            self.assertEqual(self.run_command.call_args.kwargs["env"]["HIP_VISIBLE_DEVICES"], "-1")

    def test_hip_fallback_rejects_missing_code_and_lost_steps(self):
        for output in (validation(fallback=1), validation(fallback=2, lost=1), validation(backend=2, dispatches=4)):
            self.run_command.side_effect = [validation(), output]
            with self.assertRaises(ValueError):
                build.validate(Path("fbt_validate"), self.graph, "hip", False)

    def test_hardware_requires_dispatches_and_unmasked_gpu(self):
        for output in (validation(fallback=2), validation(backend=2)):
            self.run_command.side_effect = [validation(), validation(fallback=3), output]
            with self.assertRaises(ValueError):
                build.validate(Path("fbt_validate"), self.graph, "hip", True)
        self.run_command.side_effect = [validation(), validation(fallback=3), validation(backend=2, dispatches=24)]
        stats = build.validate(Path("fbt_validate"), self.graph, "hip", True)
        self.assertEqual(stats["hip"]["dispatches"], 24)
        self.assertEqual(self.run_command.call_args.kwargs["env"], dict(os.environ))
        self.assertEqual(self.run_command.call_args.args, (Path("fbt_validate"), self.graph, "--learning", "--hip", "--matrix"))

    def test_rejects_unverified_matrix(self):
        self.run_command.side_effect = [validation().replace("spike_counts=exact", "")]
        with self.assertRaisesRegex(ValueError, "matrix validation"):
            build.validate(Path("fbt_validate"), self.graph, "cpu", False)

    def test_metal_dispatch_and_fallback(self):
        gpu = validation(backend=4, dispatches=12)
        for automatic in (validation(fallback=3), gpu):
            self.run_command.side_effect = [validation(), automatic, gpu]
            checks = build.validate(Path("fbt_validate"), self.graph, "metal", True)
            self.assertEqual(checks["metal"]["dispatches"], 12)
            self.assertEqual(self.run_command.call_args.args[-2:], ("--metal", "--matrix"))

        for invalid in (validation(fallback=1), validation(fallback=4), validation(backend=4), validation(backend=2, dispatches=12)):
            self.run_command.side_effect = [validation(), invalid]
            with self.assertRaises(ValueError):
                build.validate(Path("fbt_validate"), self.graph, "metal", False)

        self.run_command.side_effect = [validation(), gpu, validation(fallback=3)]
        with self.assertRaises(ValueError):
            build.validate(Path("fbt_validate"), self.graph, "metal", True)

    def test_server_and_client_share_one_package(self):
        game = self.root / "Barotrauma"
        library = self.root / "libfbt.dylib"
        with patch.object(build.package, "assemble") as assemble, patch.object(build, "add_helper") as helper:
            binaries = build.build_mods(self.root, game, "1.15.41.0", "mac", self.graph, library)
        server = self.root / "managed/server"
        client = self.root / "managed/client/FlyBrainTrauma.Client.dll"
        self.assertEqual(binaries, [server / "FlyBrainTrauma.dll", server / "FlyBrainTrauma.Core.dll", client])
        calls = self.run_command.call_args_list
        self.assertEqual([call.args[2] for call in calls[:-1]],
                         [build.ROOT / "plugin/Server", build.ROOT / "plugin/Client", build.ROOT / "tools/ci/client"])
        self.assertEqual(calls[-1].args[-3:], (self.root / "managed/smoke/ClientSmoke.dll", game, client))
        assemble.assert_called_once_with(server, library, self.graph, build.ROOT / "package", self.root / "mods",
                                         "mac", client_dll=client, game_dir=game, version="1.15.41.0",
                                         mac_x64_references=False)
        helper.assert_called_once_with(self.root / "mods", self.root / "fbt_helper")

    def test_only_product_symbols(self):
        library = self.root / "libfbt.dylib"
        self.assertEqual(build.symbols(self.root, library, []), [])
        self.assertFalse((self.root / "symbols").exists())
        (self.root / "other.pdb").write_bytes(b"other")
        (self.root / "FlyBrainTrauma.pdb").write_bytes(b"symbols")
        (self.root / "libfbt.dylib.dSYM").mkdir()
        names = build.symbols(self.root, library, [self.root / "FlyBrainTrauma.dll"])
        self.assertEqual(set(names), {"FlyBrainTrauma.pdb", "libfbt.dylib.dSYM"})
        self.assertEqual(set(names), {path.name for path in (self.root / "symbols").iterdir()})


if __name__ == "__main__":
    unittest.main()
