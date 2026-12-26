import gzip
import hashlib
import io
import os
import sys
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

import bootstrap


class DependencyTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)

    def test_checkout_requires_sha256_but_exported_sources_need_no_git(self):
        with patch.object(bootstrap, "ROOT", self.root), patch("bootstrap.subprocess.check_output") as git:
            bootstrap.check_checkout()
            git.assert_not_called()

            (self.root / ".git").mkdir()
            git.return_value = "sha1\n"
            with self.assertRaisesRegex(ValueError, "SHA-256"):
                bootstrap.check_checkout()

            git.return_value = "sha256\n"
            bootstrap.check_checkout()
            git.assert_called_with(["git", "rev-parse", "--show-object-format"], cwd=self.root, text=True)

    def test_offline_sources_restore_missing_or_changed_files(self):
        with patch("bootstrap.urllib.request.urlopen") as fetch:
            bootstrap.dependencies(self.root)
            for library in ("googletest", "benchmark"):
                self.assertTrue((self.root / library / "LICENSE").is_file())
                self.assertTrue((self.root / library / "CMakeLists.txt").is_file())

            license_path = self.root / "metal-cpp/LICENSE.txt"
            os.utime(license_path, (1, 1))
            stamp = license_path.stat().st_mtime_ns
            cmake = self.root / "googletest/CMakeLists.txt"
            original = cmake.read_bytes()
            cmake.write_bytes(b"changed")

            bootstrap.dependencies(self.root)
            self.assertEqual(cmake.read_bytes(), original)
            self.assertEqual(license_path.stat().st_mtime_ns, stamp)
            fetch.assert_not_called()

    def test_archive_digest_checked_before_unpacking(self):
        name = "googletest.tar.gz"
        (self.root / name).write_bytes(b"truncated")
        with patch.multiple(bootstrap, ROOT=self.root, DEPENDENCIES={name: "0" * 64}), \
                self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            bootstrap.dependencies(self.root / "build")

    def test_dependency_entries_stay_in_their_own_directory(self):
        for entry, kind in (("other/LICENSE", tarfile.REGTYPE), ("googletest/../LICENSE", tarfile.REGTYPE),
                            ("googletest/link", tarfile.SYMTYPE), ("googletest/a:b", tarfile.REGTYPE),
                            ("googletest/a\\b", tarfile.REGTYPE)):
            with self.subTest(entry=entry):
                source = self.root / "googletest.tar.gz"
                with tarfile.open(source, "w:gz") as archive:
                    member = tarfile.TarInfo(entry)
                    member.type = kind
                    archive.addfile(member)

                pins = {source.name: hashlib.sha256(source.read_bytes()).hexdigest()}
                with patch.multiple(bootstrap, ROOT=self.root, DEPENDENCIES=pins), \
                        self.assertRaisesRegex(ValueError, "Invalid dependency entry"):
                    bootstrap.dependencies(self.root / "build")


class WindowsToolchainTests(unittest.TestCase):
    def test_prefer_the_visual_studio_llvm_pair_over_standalone_tools(self):
        with tempfile.TemporaryDirectory() as scratch:
            vc = Path(scratch) / "Visual Studio/VC"
            llvm = vc / "Tools/Llvm/x64/bin"
            llvm.mkdir(parents=True)
            compiler = llvm / "clang-cl.exe"
            linker = llvm / "lld-link.exe"
            compiler.touch()
            env = {"VCINSTALLDIR": str(vc), "VSCMD_ARG_TGT_ARCH": "x64", "INCLUDE": "kit", "LIB": "crt"}
            standalone = Path(scratch) / "LLVM/bin"

            with patch.dict(os.environ, env), patch.object(bootstrap, "program", side_effect=lambda name: standalone / name) as lookup:
                flags = bootstrap.windows_tools()
                self.assertIn(f"-DCMAKE_CXX_COMPILER={standalone.as_posix()}/clang-cl", flags)
                self.assertIn(f"-DCMAKE_LINKER={standalone.as_posix()}/lld-link", flags)
                linker.touch()
                lookup.reset_mock()
                flags = bootstrap.windows_tools()
                lookup.assert_not_called()

            for language in ("C", "CXX"):
                self.assertIn(f"-DCMAKE_{language}_COMPILER={compiler.as_posix()}", flags)
            self.assertIn(f"-DCMAKE_LINKER={linker.as_posix()}", flags)
            self.assertIn("-DCXXFEATURECHECK_DEBUG=ON", flags)


class BundledGraphTests(unittest.TestCase):
    def test_fresh_checkout_restores_the_pinned_graph_offline(self):
        with tempfile.TemporaryDirectory() as scratch, patch("bootstrap.urllib.request.urlopen") as fetch:
            graph = Path(scratch) / "cache" / bootstrap.GRAPH.name
            with patch.object(bootstrap, "GRAPH", graph):
                self.assertEqual(bootstrap.graph(), graph)
                self.assertEqual(bootstrap.verify(graph, bootstrap.GRAPH_SHA256), graph)
            fetch.assert_not_called()


class BootstrapTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory()
        self.addCleanup(self.scratch.cleanup)
        self.root = Path(self.scratch.name)
        source = self.root / "graph.fbg.gz"
        source.write_bytes(gzip.compress(b"graph", mtime=0))
        self.enterContext(patch.multiple(bootstrap, DOWNLOADS=self.root / "downloads", WORK=self.root / "build",
                                         GRAPH_ARCHIVE=source,
                                         GRAPH_ARCHIVE_SHA256=hashlib.sha256(source.read_bytes()).hexdigest(),
                                         GRAPH=self.root / "cache/graph.fbg",
                                         GRAPH_SHA256=hashlib.sha256(b"graph").hexdigest()))
        self.fetch = self.enterContext(patch("bootstrap.urllib.request.urlopen"))
        self.fetch.side_effect = AssertionError("Unexpected network request")

    def test_download_checks_bytes_on_first_use_and_cache_hits(self):
        self.fetch.side_effect = [io.BytesIO(b"truncated"), io.BytesIO(b"source")]
        args = ("headers.tar.gz", f"https://codeload.github.com/ROCm/hip/tar.gz/refs/tags/{bootstrap.ROCM}", hashlib.sha256(b"source").hexdigest())
        with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            bootstrap.download(*args)
        self.assertEqual(list(bootstrap.DOWNLOADS.iterdir()), [])
        cached = bootstrap.download(*args)
        self.assertEqual(bootstrap.download(*args), cached)
        cached.write_bytes(b"bad")
        with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            bootstrap.download(*args)
        self.assertEqual(self.fetch.call_count, 2)

    def test_graph_unpacks_offline_and_checks_cache_hits(self):
        with patch.object(sys, "platform", "win32"), patch("bootstrap.subprocess.run") as run:
            self.assertEqual(bootstrap.graph().read_bytes(), b"graph")
            self.assertEqual(bootstrap.graph(), bootstrap.GRAPH)
            bootstrap.GRAPH.write_bytes(b"bad")
            with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
                bootstrap.graph()
            self.assertEqual(bootstrap.GRAPH.read_bytes(), b"bad")
            run.assert_not_called()

    def test_graph_checks_archive_before_extraction(self):
        bootstrap.GRAPH_ARCHIVE.write_bytes(b"bad")
        with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            bootstrap.graph()
        self.assertFalse(bootstrap.GRAPH.exists())

    def test_graph_never_installs_incorrect_decompressed_bytes(self):
        with patch.object(bootstrap, "GRAPH_SHA256", hashlib.sha256(b"wrong").hexdigest()):
            with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
                bootstrap.graph()
        self.assertEqual(list(bootstrap.GRAPH.parent.iterdir()), [])

    def test_windows_uses_the_x64_developer_prompt_and_clang_cl(self):
        env = {"ProgramFiles(x86)": str(self.root), "COMSPEC": "cmd.exe"}
        prompt = "INCLUDE=kit\nLIB=crt\nPATH=tools\nVSCMD_ARG_TGT_ARCH=x64\nUSERPROFILE=ignore\n"

        with patch.object(sys, "platform", "win32"), patch("bootstrap.platform.machine", return_value="AMD64"), \
                patch.dict(os.environ, env, clear=True), patch("bootstrap.program", side_effect=lambda name: self.root / name), \
                patch("bootstrap.subprocess.check_output", side_effect=[str(self.root), prompt]) as output:
            flags = bootstrap.configure("windows-x64-cpu")
            self.assertEqual(os.environ["LIB"], "crt")
            self.assertEqual(os.environ["INCLUDE"], "kit")
            self.assertNotIn("USERPROFILE", os.environ)
            self.assertIn("VsDevCmd.bat", output.call_args.args[0])
            bootstrap.windows_tools()
            self.assertEqual(output.call_count, 2)

        self.fetch.assert_not_called()
        self.assertIn("-DFBT_ENABLE_HIP=OFF", flags)
        self.assertIn("-DCMAKE_CXX_COMPILER_TARGET=x86_64-pc-windows-msvc", flags)

        for setting in ("C", "CXX"):
            self.assertIn(f"-DCMAKE_{setting}_COMPILER={self.root.as_posix()}/clang-cl", flags)

        self.assertIn(f"-DCMAKE_LINKER={self.root.as_posix()}/lld-link", flags)

    def test_windows_requires_a_complete_x64_environment(self):
        env = {"ProgramFiles(x86)": str(self.root), "COMSPEC": "cmd.exe"}

        with patch.dict(os.environ, env, clear=True), patch("bootstrap.subprocess.check_output", return_value=""):
            with self.assertRaisesRegex(RuntimeError, "Windows SDK"):
                bootstrap.msvc_environment()

        for prompt in ("VSCMD_ARG_TGT_ARCH=x86\nINCLUDE=kit\nLIB=crt\nPATH=bin", "VSCMD_ARG_TGT_ARCH=x64"):
            with patch.dict(os.environ, env, clear=True), patch("bootstrap.subprocess.check_output", side_effect=["VS", prompt]):
                with self.assertRaisesRegex(RuntimeError, "x64 developer"):
                    bootstrap.msvc_environment()

    def test_hip_includes_only_header_trees(self):
        for repo, include, _ in bootstrap.ROCM_HEADERS:
            with tarfile.open(self.root / f"{repo}.tar.gz", "w:gz") as archive:
                prefix = f"{repo}-{bootstrap.ROCM}"
                archive.addfile(tarfile.TarInfo(f"{prefix}/{include}/hip/{repo}.h"))
                archive.addfile(tarfile.TarInfo(f"{prefix}/examples/unused"))

        def source(name, url, digest):
            return self.root / (name.split("-")[0] + ".tar.gz")

        with patch.object(bootstrap, "download", side_effect=source):
            generated, hip, clr = bootstrap.hip_headers()
        self.assertIn("HIP_VERSION_MAJOR 6", (generated / "hip/hip_version.h").read_text())
        self.assertTrue((hip / "hip/hip.h").is_file())
        self.assertTrue((clr / "hip/clr.h").is_file())
        self.assertEqual(list(bootstrap.WORK.rglob("unused")), [])

    def test_hip_rejects_header_path_escape(self):
        archive = self.root / "headers.tar.gz"
        with tarfile.open(archive, "w:gz") as package:
            package.addfile(tarfile.TarInfo(f"hip-{bootstrap.ROCM}/include/../unexpected"))
        with patch.object(bootstrap, "download", return_value=archive), self.assertRaisesRegex(ValueError, "Invalid HIP"):
            bootstrap.hip_headers()

    def test_device_compiler_is_separate_from_host_compiler(self):
        with patch.object(sys, "platform", "linux"), patch("bootstrap.platform.machine", return_value="x86_64"), \
                patch.dict(os.environ, {"CXX": "host", "FBT_HIP_COMPILER": "device"}), \
                patch.object(bootstrap, "program", side_effect=lambda name: self.root / name), \
                patch.object(bootstrap, "hip_headers", return_value=[self.root / "hip", self.root / "clr"]), \
                patch("bootstrap.subprocess.check_output", return_value="x86 - x86") as targets:
            with self.assertRaisesRegex(RuntimeError, "AMDGPU"):
                bootstrap.configure("linux-x64-hip")
            targets.return_value = "Registered Targets:\n    amdgcn - AMD GCN GPUs\n"
            flags = bootstrap.configure("linux-x64-hip")
            self.assertIn("-DFBT_ENABLE_HIP=ON", flags)
            self.assertIn(f"-DFBT_HIP_COMPILER={self.root.as_posix()}/device", flags)
            self.assertIn(f"-DCMAKE_CXX_COMPILER={self.root.as_posix()}/host", flags)
            self.assertIn(f"-DFBT_HIP_HEADERS={self.root.as_posix()}/hip;{self.root.as_posix()}/clr", flags)
            self.assertNotIn("-DFBT_ENABLE_CUDA=ON", flags)

            os.environ["FBT_CUDA_COMPILER"] = "nvidia"
            with self.assertRaisesRegex(RuntimeError, "NVPTX"):
                bootstrap.configure("linux-x64-hip")
            targets.return_value += "    nvptx64 - NVIDIA PTX 64-bit\n"
            flags = bootstrap.configure("linux-x64-hip")
            self.assertIn("-DFBT_ENABLE_HIP=ON", flags)
            self.assertIn("-DFBT_ENABLE_CUDA=ON", flags)
            self.assertIn(f"-DFBT_CUDA_COMPILER={self.root.as_posix()}/nvidia", flags)

    def test_local_metal_sdk(self):
        with patch.object(sys, "platform", "darwin"), patch.dict(os.environ, {"FBT_METAL_CPP": str(self.root)}), \
                patch.object(bootstrap, "program", return_value=self.root / "clang"):
            self.assertIn(f"-DFBT_METAL_CPP={self.root.resolve().as_posix()}", bootstrap.configure("macos-x64"))

    def test_macos_architectures_and_host_mismatches(self):
        with patch.object(sys, "platform", "darwin"), patch.object(bootstrap, "program", return_value=self.root / "clang"):
            for target, arch in (("macos-arm64", "arm64"), ("macos-x64", "x86_64")):
                flags = bootstrap.configure(target)
                self.assertIn(f"-DCMAKE_OSX_ARCHITECTURES={arch}", flags)
                self.assertIn("-DCMAKE_OSX_DEPLOYMENT_TARGET=27.0", flags)
                self.assertIn("-DFBT_ENABLE_METAL=ON", flags)
                self.assertIn("-DFBT_ENABLE_HIP=OFF", flags)
            with self.assertRaisesRegex(ValueError, "Unsupported"):
                bootstrap.configure("macos-hip")
            with self.assertRaisesRegex(RuntimeError, "matching runner"):
                bootstrap.configure("windows-x64-hip")


if __name__ == "__main__":
    unittest.main()
