import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch


sys.path.insert(0, str(Path(__file__).resolve().parent))

import workflow


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.outputs = Path(self.enterContext(tempfile.TemporaryDirectory())) / "outputs"
        self.revision = "c" * 64
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_OUTPUT": str(self.outputs), "DEFAULT_BRANCH": "main", "GITHUB_SHA": self.revision,
            "GITHUB_EVENT_NAME": "push", "GITHUB_REF": "refs/tags/v0.1.7", "GITHUB_REPOSITORY": "team/FlyBrainTrauma",
            "WORKSHOP_WINDOWS": "true", "WORKSHOP_MACOS": "true", "WORKSHOP_LINUX": "false",
            "RELEASE_RUN": "416", "REVIEW_DIGEST": "2" * 64,
        }, clear=True))
        self.ancestry = self.enterContext(patch("workflow.subprocess.run"))
        self.commands = self.enterContext(patch("workflow.subprocess.check_output", side_effect=self.reply))
        self.version = "0.1.7"
        self.tag_commit = self.revision
        self.run_info = {"path": ".github/workflows/release.yml", "head_repository": {"full_name": "team/FlyBrainTrauma"},
                         "status": "completed", "conclusion": "success", "head_sha": self.revision,
                         "event": "push", "head_branch": "v0.1.7"}
        self.artifacts = [{"id": 97, "expired": False}]

    def reply(self, args, text):
        self.assertTrue(text)
        endpoint = "repos/team/FlyBrainTrauma/actions/runs/416"
        if args == ("gh", "api", endpoint):
            return json.dumps(self.run_info)
        if args == ("gh", "api", endpoint + "/artifacts?name=release-review"):
            return json.dumps({"artifacts": self.artifacts})
        if args == ("git", "rev-parse", "--verify", f"{self.revision}^{{commit}}"):
            return self.revision
        if args == ("git", "show", f"{self.revision}:plugin/Server/FlyBrainTrauma.csproj"):
            return f"<Project><PropertyGroup><Version>{self.version}</Version></PropertyGroup></Project>"
        if args == ("git", "tag", "--points-at", self.revision, "--list", "v0.1.7+rev.2"):
            return args[-1] if self.tag_commit == self.revision else ""
        if args == ("git", "rev-parse", "refs/tags/v0.1.7^{commit}"):
            return self.tag_commit
        self.fail(args)

    def test_windows_pinned_toolchain_requires_linked_kernel_and_excludes_runtime(self):
        root = self.outputs.parent
        llvm = "_rocm_sdk_core/lib/llvm"
        files = ["bin/clang++.exe", "bin/clang.exe", "bin/lld.exe", "lib/clang/22/include/stdint.h"]
        archive = root / workflow.AMD_SDK
        with zipfile.ZipFile(archive, "x") as sdk:
            for name in files:
                sdk.writestr(f"{llvm}/{name}", name)
            sdk.writestr(f"{llvm}/bin/ld.lld.exe", "ld.lld.exe")
            sdk.writestr("_rocm_sdk_core/bin/amdhip64_7.dll", b"runtime")
        os.environ["GITHUB_ENV"] = str(self.outputs)
        with patch.object(workflow.bootstrap, "WORK", root), patch.object(workflow.bootstrap, "download", return_value=archive):
            workflow.windows_hip()
        for name in files:
            self.assertEqual((root / llvm / name).read_text(), name)
        self.assertFalse((root / "_rocm_sdk_core/bin/amdhip64_7.dll").exists())
        compiler = root / llvm / "bin/clang++.exe"
        self.ancestry.assert_called_once_with([sys.executable, "-I", "-B", "tools/scripts/build_kernel.py",
                                              compiler, "engine/src/sparse.hip", root / "probe.inc"], check=True)
        self.assertEqual(self.outputs.read_text(), f"FBT_HIP_COMPILER={compiler}\n")

    def test_failed_compiler_override_does_not_export_a_path(self):
        os.environ.update(FBT_HIP_COMPILER="clang++", GITHUB_ENV=str(self.outputs))
        self.ancestry.side_effect = subprocess.CalledProcessError(1, "clang++")
        with patch.object(workflow.bootstrap, "WORK", self.outputs.parent), \
                patch.object(workflow.bootstrap, "hip_compiler", return_value=Path("clang++")), \
                self.assertRaises(subprocess.CalledProcessError):
            workflow.windows_hip()
        self.assertFalse(self.outputs.exists())

    def test_nvidia_kernel_is_assembled_for_every_card_before_the_build_uses_it(self):
        root = self.outputs.parent
        os.environ["GITHUB_ENV"] = str(self.outputs)
        for platform, packed, tool in (("linux", "xztar", "ptxas"), ("win32", "zip", "ptxas.exe")):
            name, checksum = workflow.NVIDIA_TOOLS[platform]
            folder = name.removesuffix(".tar.xz").removesuffix(".zip")
            staged = root / f"staged-{platform}"
            (staged / folder / "bin").mkdir(parents=True)
            (staged / folder / "bin" / tool).write_text(tool)
            archive = Path(shutil.make_archive(root / folder, packed, staged))
            self.ancestry.reset_mock()
            with self.subTest(platform), patch.object(sys, "platform", platform), \
                    patch.object(workflow.bootstrap, "WORK", root / platform), \
                    patch.object(workflow.bootstrap, "cuda_compiler", return_value=Path("nvidia")), \
                    patch.object(workflow.bootstrap, "download", return_value=archive) as download:
                workflow.cuda()
                self.assertEqual(download.call_args.args[0], name)
                self.assertEqual(download.call_args.args[2], checksum)
                assembler = root / platform / folder / "bin" / tool
                self.assertEqual(assembler.read_text(), tool)
                build, *checks = [call.args[0] for call in self.ancestry.call_args_list]
                self.assertEqual(build[3:], ["tools/scripts/build_kernel.py", Path("nvidia"),
                                             "engine/src/sparse.cuda", root / platform / "nvidia.inc"])
                self.assertEqual([check[:3] for check in checks],
                                 [[assembler, "--gpu-name", card] for card in workflow.NVIDIA_CARDS])
                self.assertTrue(all(check[-1] == root / platform / "nvidia.ptx" for check in checks))
        self.assertEqual(self.outputs.read_text(), "FBT_CUDA_COMPILER=nvidia\n" * 2)

    def test_rejected_nvidia_kernel_does_not_export_a_compiler(self):
        os.environ["GITHUB_ENV"] = str(self.outputs)
        self.ancestry.side_effect = [None, subprocess.CalledProcessError(1, "ptxas")]
        with patch.object(workflow.bootstrap, "WORK", self.outputs.parent), \
                patch.object(workflow.bootstrap, "cuda_compiler", return_value=Path("nvidia")), \
                patch.object(workflow, "nvidia_assembler", return_value=Path("ptxas")), \
                self.assertRaises(subprocess.CalledProcessError):
            workflow.cuda()
        self.assertFalse(self.outputs.exists())

    def test_tag_uses_the_licensed_x64_mac_by_default(self):
        workflow.plan()
        self.ancestry.assert_called_once_with(["git", "merge-base", "--is-ancestor", self.revision,
                                              "refs/remotes/origin/main"], check=True)
        fields = dict(line.split("=", 1) for line in self.outputs.read_text().splitlines())
        self.assertEqual(fields["version"], "0.1.7")
        self.assertEqual(fields["targets"], "macos-x64")
        self.assertEqual(json.loads(fields["matrix"]), {"include": [
            {"target": "macos-x64", "label": "macos-x64", "hardware": False}]})

    def test_manual_can_prepare_before_tagging(self):
        os.environ.update(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                          FBT_RELEASE_TARGETS="macos-x64, linux-x64-cpu")
        workflow.plan()
        self.assertIn("targets=macos-x64,linux-x64-cpu", self.outputs.read_text())
        self.assertEqual(self.commands.call_count, 2)

    def test_deferred_downloads_wait_only_for_steam_in_the_current_attempt(self):
        linux, mac, windows = ("Build " + host for host in ("linux", "macos", "windows"))
        jobs = [{"name": name, "status": "in_progress", "steps": [
            {"name": "Download Barotrauma", "status": "completed"},
            {"name": "Resume Barotrauma", "status": "queued"},
        ]} for name in (windows, mac, linux)]

        jobs[0]["steps"][0]["status"] = "in_progress"
        self.assertTrue(workflow.downloads_pending(jobs, linux))
        jobs[0]["steps"][0]["status"] = "completed"
        self.assertFalse(workflow.downloads_pending(jobs, linux))
        self.assertTrue(workflow.downloads_pending(jobs, mac))
        self.assertTrue(workflow.downloads_pending(jobs, windows))

        jobs[2]["steps"][1]["status"] = "completed"
        self.assertFalse(workflow.downloads_pending(jobs, mac))
        self.assertTrue(workflow.downloads_pending(jobs, windows))
        jobs[1]["status"] = "completed"
        self.assertFalse(workflow.downloads_pending(jobs, windows))

        os.environ.update(GITHUB_RUN_ID="14", GITHUB_RUN_ATTEMPT="2", TARGETS="windows")
        self.commands.side_effect = [json.dumps({"jobs": jobs})]
        workflow.wait_for_steam()
        self.commands.assert_called_once_with(("gh", "api", "repos/team/FlyBrainTrauma/actions/runs/14/attempts/2/jobs"),
                                              text=True)

    def test_workshop_main_is_unlisted_and_numbered_per_run(self):
        self.version = "0.1.7.2"
        os.environ.update(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                          IMMUTABLE_RELEASE="false", VISIBILITY="unlisted", GITHUB_RUN_NUMBER="42")
        workflow.plan(workshop=True)
        self.assertIn("version=0.1.7-main.42", self.outputs.read_text().splitlines())
        self.assertEqual(self.commands.call_count, 2)

        fields = dict(line.split("=", 1) for line in self.outputs.read_text().splitlines())
        self.assertEqual(fields["targets"], "windows-x64-cpu,windows-x64-hip,macos-x64,macos-arm64")
        self.assertEqual(json.loads(fields["matrix"])["include"], [
            {"runner": "windows-2025", "targets": ["windows-x64-cpu", "windows-x64-hip"]},
            {"runner": "xcode-27", "targets": ["macos-x64", "macos-arm64"]},
        ])

        for changes in (dict(VISIBILITY="listed"), dict(VISIBILITY="public"), dict(IMMUTABLE_RELEASE=""),
                        dict(GITHUB_RUN_NUMBER="32767"), dict(GITHUB_RUN_NUMBER="0")):
            with self.subTest(changes=changes), patch.dict(os.environ, changes), self.assertRaises(ValueError):
                workflow.plan(workshop=True)

    def test_workshop_platform_selection(self):
        os.environ.update(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                          IMMUTABLE_RELEASE="false", VISIBILITY="unlisted", GITHUB_RUN_NUMBER="42",
                          WORKSHOP_WINDOWS="false", WORKSHOP_MACOS="false")
        with self.assertRaisesRegex(ValueError, "Select at least one Workshop platform"):
            workflow.plan(workshop=True)

        os.environ["WORKSHOP_LINUX"] = "true"
        workflow.plan(workshop=True)
        fields = dict(line.split("=", 1) for line in self.outputs.read_text().splitlines())
        self.assertEqual(fields["targets"], "linux-x64-cpu,linux-x64-hip")
        self.assertEqual(json.loads(fields["matrix"])["include"], [
            {"runner": "ubuntu-26.04", "targets": ["linux-x64-cpu", "linux-x64-hip"]},
        ])

    def test_workshop_immutable_requires_matching_tag_and_main_dispatch(self):
        os.environ.update(IMMUTABLE_RELEASE="true", VISIBILITY="listed", WORKSHOP_LINUX="true")
        with self.assertRaisesRegex(ValueError, "from main"):
            workflow.plan(workshop=True)
        self.version = "0.1.7.2"
        os.environ.update(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main")
        for visibility in ("listed", "unlisted"):
            os.environ["VISIBILITY"] = visibility
            workflow.plan(workshop=True)
            self.assertIn("version=0.1.7+rev.2", self.outputs.read_text().splitlines())
            self.assertIn("targets=" + ",".join(workflow.bootstrap.TARGETS), self.outputs.read_text().splitlines())

        self.tag_commit = "b" * 64
        with self.assertRaisesRegex(ValueError, "must point"):
            workflow.plan(workshop=True)
        self.version = "0.1.7.32769"
        with self.assertRaisesRegex(ValueError, "reserved"):
            workflow.plan(workshop=True)

    def test_workshop_stamp_matches_source_and_leaves_stable_unchanged(self):
        root = self.outputs.parent
        files = {name: (workflow.ROOT / name).read_bytes() for name in workflow.VERSION_FIELDS}
        for name, body in files.items():
            (root / name).parent.mkdir(parents=True, exist_ok=True)
            (root / name).write_bytes(body)
        with patch.object(workflow, "ROOT", root):
            os.environ["VERSION"] = "0.1.7+rev.2"
            workflow.stamp()
            self.assertEqual(files, {name: (root / name).read_bytes() for name in files})
            original = workflow.ElementTree.fromstring(files[workflow.PROJECT]).findtext(".//Version")
            base = ".".join(original.split(".")[:3])
            os.environ["VERSION"] = base + "-main.42"
            workflow.stamp()
            for name, field in workflow.VERSION_FIELDS.items():
                expected = files[name].replace(field.format(original).encode(), field.format(base + ".32810").encode())
                self.assertEqual((root / name).read_bytes(), expected)
            with self.assertRaisesRegex(ValueError, "differs"):
                workflow.stamp_main(files.copy(), "9.9.9-main.1")
            with self.assertRaisesRegex(ValueError, "CMakeLists"):
                workflow.stamp_main(files | {"CMakeLists.txt": b""}, os.environ["VERSION"])

    def test_hardware_labels_are_opt_in_per_backend(self):
        for hip, metal in (("true", "false"), ("false", "true"), ("true", "true")):
            plan = workflow.release_matrix(",".join(workflow.bootstrap.TARGETS), hip, metal)
            self.assertEqual(len(plan["include"]), 6)
            for row in plan["include"]:
                target = row["target"]
                expected = ({"windows-x64-hip", "linux-x64-hip"} if hip == "true" else set())
                if metal == "true":
                    expected.update({"macos-x64", "macos-arm64"})
                self.assertEqual(row["hardware"], target in expected)
                self.assertEqual(row["label"], target + ("-hardware" if target in expected else ""))

    def test_no_arbitrary_runner_or_silent_hardware_downgrade(self):
        for args in (("other", "", ""), ("macos-x64,macos-x64", "", ""), ("", "yes", ""), ("", "", "1")):
            with self.assertRaises(ValueError):
                workflow.release_matrix(*args)

    def test_mod_revision_uses_semver_build_metadata(self):
        self.version = "0.1.7.2"
        self.assertEqual(workflow.version_at(self.revision, "main"), "0.1.7+rev.2")

    def test_disallow_unmerged_revisions_and_bad_versions(self):
        with self.assertRaises(ValueError):
            workflow.version_at("main", "main")
        for self.version in ("1.03.2", "v0.1.7", "2.1", "0.1.7-rc1", "1.2.3.0", "1.2.3.4.5"):
            with self.assertRaises(ValueError):
                workflow.version_at(self.revision, "main")
        self.ancestry.side_effect = subprocess.CalledProcessError(1, "git")
        with self.assertRaises(subprocess.CalledProcessError):
            workflow.plan()
        self.assertFalse(self.outputs.exists())

    def test_reject_untrusted_refs_and_mistagged_versions(self):
        for event, ref in (("push", "refs/tags/v0.1.8"), ("push", "refs/heads/main"),
                           ("workflow_dispatch", "refs/heads/topic"), ("pull_request", "refs/pull/1/merge")):
            os.environ.update(GITHUB_EVENT_NAME=event, GITHUB_REF=ref)
            with self.assertRaises(ValueError):
                workflow.plan()
        self.assertFalse(self.outputs.exists())

    def test_review_fixes_the_artifact_id_for_both_workflow_events(self):
        workflow.review()
        self.run_info.update(event="workflow_dispatch", head_branch="main")
        workflow.review()
        self.assertEqual(self.outputs.read_text().splitlines(), ["version=0.1.7", f"revision={self.revision}",
                                                                "artifact=97"] * 2)

    def test_plan_and_review_keep_the_full_sha256_commit(self):
        self.revision = self.tag_commit = "d" * 64
        os.environ["GITHUB_SHA"] = self.run_info["head_sha"] = self.revision
        workflow.plan()
        workflow.review()
        self.assertIn(f"revision={self.revision}", self.outputs.read_text().splitlines())

    def test_reject_sha1_before_querying_git(self):
        with self.assertRaises(ValueError):
            workflow.version_at("c" * 40, "main")
        self.commands.assert_not_called()
        self.ancestry.assert_not_called()

    def test_reject_mismatched_commit(self):
        self.commands.side_effect = None
        self.commands.return_value = "d" * 64
        with self.assertRaises(ValueError):
            workflow.version_at(self.revision, "main")
        self.ancestry.assert_not_called()

    def test_fail_before_query_on_invalid_human_inputs(self):
        for key, value in (("RELEASE_RUN", "41/6"), ("RELEASE_RUN", "0"), ("REVIEW_DIGEST", "A" * 64),
                           ("REVIEW_DIGEST", "a" * 40), ("REVIEW_DIGEST", "a" * 63), ("REVIEW_DIGEST", "xyz")):
            with patch.dict(os.environ, {key: value}), self.assertRaises(ValueError):
                workflow.review()
        self.commands.assert_not_called()

    def test_reject_wrong_provenance_tag_and_artifacts(self):
        for key, value in (("path", ".github/workflows/ci.yml"), ("head_repository", {"full_name": "fork/repo"}),
                           ("status", "queued"), ("conclusion", "failure"), ("event", "pull_request"),
                           ("head_branch", "main"), ("head_branch", "v0.1.8")):
            with patch.dict(self.run_info, {key: value}), self.assertRaises(ValueError):
                workflow.review()
        with patch.object(self, "tag_commit", "e" * 64), self.assertRaises(ValueError):
            workflow.review()
        for self.artifacts in ([], [{"expired": True}], self.artifacts * 2):
            with self.assertRaises(ValueError):
                workflow.review()
        self.assertFalse(self.outputs.exists())


if __name__ == "__main__":
    unittest.main()
