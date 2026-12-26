import json
import sys
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import package_release as release
import bootstrap
import build as builder
import game_runtime
import install
import package
from test_game_runtime import assembly_image, native_image
from test_install import host_target


class PackageFixture(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.project = ElementTree.parse(release.ROOT / "plugin/Server/FlyBrainTrauma.csproj")
        self.mod_version = self.project.findtext(".//Version")
        self.version = self.mod_version
        if self.version.count(".") == 3:
            base, _, revision = self.version.rpartition(".")
            self.version = f"{base}+rev.{revision}"
        self.source = self.root / host_target()
        self.source.mkdir()
        self.out = self.root / "dist"
        self.platform, self.folder, _, self.library, _ = install.TARGETS[host_target()]
        self.native = self.root / self.library
        self.native.write_bytes(native_image(self.platform))
        self.graph = self.root / bootstrap.GRAPH.name
        self.graph.write_bytes(b"connectome")
        self.enterContext(patch.object(bootstrap, "GRAPH_SHA256", install.sha256(self.graph)))
        cpu = {"backend": 1, "fallback": 0, "spikes": 19, "pairings": 24, "dispatches": 0}
        self.evidence = {
            "target": host_target(), "platform": self.platform, "game": "1.15.41.0", "mods": True,
            "graph_sha256": bootstrap.GRAPH_SHA256, "native_sha256": install.sha256(self.native),
            "hardware": False, "symbols": [], "ctest": 103, "dotnet": {"normal": 156, "fresh": 1},
            "replay": {"brains": 2, "frames": 12, "steps": 400, "spikes": 104347,
                       "commands_fnv": "bb2f90dc39e0825f", "state_fnv": "4f26754b22fd092b"},
            "validation": {"cpu": cpu, "auto": {**cpu, "fallback": 1}},
        }

    def evidence_file(self):
        (self.source / "evidence.json").write_text(json.dumps(self.evidence), encoding="utf-8")

    def stage(self):
        for name in ("FlyBrainTrauma", "FlyBrainTrauma.Core", "FlyBrainTrauma.Client"):
            assembly = self.mod_version + ".0" if self.mod_version.count(".") == 2 else self.mod_version
            image = assembly_image(name, assembly, self.platform, pe32=True)
            if name.endswith(".Client"):
                image += game_runtime.monogame_name(self.platform).encode()
            (self.root / (name + ".dll")).write_bytes(image)
        runtime = ".NETCoreApp,Version=v8.0"
        deps = {"runtimeTarget": {"name": runtime}, "targets": {runtime: {
            "FlyBrainTrauma/" + self.mod_version: {"dependencies": {"FlyBrainTrauma.Core": self.mod_version}},
            "FlyBrainTrauma.Core/" + self.mod_version: {},
        }}}
        (self.root / "FlyBrainTrauma.deps.json").write_text(json.dumps(deps))
        mods = self.source / "mods"
        package.assemble(self.root, self.native, self.graph, release.ROOT / "package", mods, self.platform,
                         client_dll=self.root / "FlyBrainTrauma.Client.dll")
        if self.platform == "mac":
            helper = self.root / install.HELPER
            helper.write_bytes(native_image("mac-arm64", library=False))
            builder.add_helper(mods, helper)
        self.evidence_file()
        return release.metadata(self.source, self.version, "uncommitted", True)


class ReleaseTests(PackageFixture):
    def test_local_requires_explicit_opt_in(self):
        self.evidence_file()
        with self.assertRaises(ValueError):
            release.metadata(self.source, self.version, "uncommitted", False)
        with self.assertRaises(ValueError):
            release.metadata(self.source, "0.1.6", "a" * 64, False)
        self.assertFalse(release.metadata(self.source, self.version, "a" * 64, False)["local"])

    def test_full_commit_ids_and_fixed_size_asset_digests(self):
        self.evidence_file()

        revision = "a" * 64
        self.assertEqual(release.metadata(self.source, self.version, revision, False)["revision"], revision)

        for revision in ("a" * 7, "a" * 40, "a" * 63, "a" * 65, "g" * 64, "A" * 64, "0" * 64):
            with self.subTest(revision=revision), self.assertRaises(ValueError):
                release.metadata(self.source, self.version, revision, False)
        with self.assertRaises(ValueError):
            release.metadata(self.source, self.version, "a" * 40, True)

        self.evidence["native_sha256"] = "b" * 40
        self.evidence_file()
        with self.assertRaisesRegex(ValueError, "Invalid build digests"):
            release.metadata(self.source, self.version, "a" * 64, False)

    def test_missing_fresh_process(self):
        self.evidence["dotnet"]["fresh"] = 0
        self.evidence_file()
        with self.assertRaises(ValueError):
            release.metadata(self.source, self.version, "a" * 64, False)

    def test_lost_replay_steps(self):
        self.evidence["replay"]["steps"] = 399
        self.evidence_file()
        with self.assertRaises(ValueError):
            release.metadata(self.source, self.version, "a" * 64, False)

    def test_unverified_hardware(self):
        self.evidence.update(target="linux-x64-hip", platform="linux", hardware=True)
        self.evidence["validation"]["auto"]["fallback"] = 2
        self.evidence["validation"]["hip"] = dict(self.evidence["validation"]["cpu"], backend=2)
        self.evidence_file()
        with self.assertRaises(ValueError):
            release.metadata(self.source, self.version, "a" * 64, False)

    def test_metal_fallback(self):
        self.evidence.update(target="macos-x64", platform="mac", backend="metal")
        self.evidence["validation"]["auto"]["fallback"] = 3
        self.evidence_file()
        build = release.metadata(self.source, self.version, "a" * 64, False)
        self.assertEqual(build["backend"], "metal")
        self.assertLessEqual({"Metal-CPP.txt", "Azoth-Engine.txt", "corsix-amx.txt"}, release.required_licenses(build))
        self.assertFalse(build["evidence"]["hardware"])

    def test_metal_dispatch(self):
        self.evidence.update(target="macos-arm64", platform="mac-arm64", backend="metal", hardware=True)
        gpu = dict(self.evidence["validation"]["cpu"], backend=4, dispatches=8)
        self.evidence["validation"].update(auto=gpu, metal=gpu)
        self.evidence_file()
        build = release.metadata(self.source, self.version, "a" * 64, False)
        self.assertTrue(build["evidence"]["hardware"])

    def test_mac_game_reference_architecture(self):
        self.evidence.update(target="macos-arm64", platform="mac-arm64", game_platform="mac")
        self.evidence_file()
        build = release.metadata(self.source, self.version, "a" * 64, False)
        self.assertEqual(build["evidence"]["game_platform"], "mac")

        self.evidence["game_platform"] = "linux"
        self.evidence_file()
        with self.assertRaisesRegex(ValueError, "Invalid game reference"):
            release.metadata(self.source, self.version, "a" * 64, False)

    def test_metal_deployment_target_and_frameworks(self):
        image = self.root / "native.dylib"
        image.write_bytes(native_image("mac") + b"fbt_open fbt_advance fbt_deliver fbt_settle")
        dylibs = ["native.dylib:", "@rpath/libfbt.dylib", "/usr/lib/libc++.1.dylib", "/usr/lib/libSystem.B.dylib"]
        frameworks = ["/System/Library/Frameworks/Metal.framework/Versions/A/Metal", "/usr/lib/libobjc.A.dylib"]
        exports = release.check_exports.declared(release.ROOT / "engine/include/fbt.h")
        (self.root / install.HELPER).write_bytes(native_image("mac-arm64", library=False))
        with patch.object(release.check_exports, "exported", return_value=exports), \
                patch.object(release, "inspect_binary", side_effect=[dylibs + frameworks, ["minos 27.0"], []]):
            release.verify_native(image, "mac", "metal")
        for readings in ([dylibs], [dylibs + frameworks, ["minos 26.0"]]):
            with patch.object(release.check_exports, "exported", return_value=exports), \
                    patch.object(release, "inspect_binary", side_effect=readings), self.assertRaises(ValueError):
                release.verify_native(image, "mac", "metal")

    def test_bad_dll_and_foreign_symbols(self):
        build = self.stage()
        extra = self.source / "mods" / "FlyBrainTrauma" / self.folder / "Server/Barotrauma.dll"
        extra.write_bytes(b"unexpected")
        with self.assertRaises(ValueError):
            release.mod_files(self.source, build)
        (self.source / "symbols").mkdir()
        (self.source / "symbols/Barotrauma.pdb").write_bytes(b"unexpected")
        with self.assertRaises(ValueError):
            release.symbol_files(self.source, build)

    def test_tampered_graph(self):
        build = self.stage()
        with (self.source / "mods/FlyBrainTrauma/Data" / self.graph.name).open("ab") as graph:
            graph.write(b"changed")
        with self.assertRaises(ValueError):
            release.mod_files(self.source, build)

    def test_mismatched_evidence_and_missing_notice(self):
        self.evidence["native_sha256"] = "a" * 64
        build = self.stage()
        with self.assertRaises(ValueError):
            release.mod_files(self.source, build)
        with patch.object(release, "COMMON", release.COMMON | {"Missing.txt"}), self.assertRaises(ValueError):
            release.documents(build)

    def test_windows_export_and_dependency_checks(self):
        path = self.root / "native.dll"
        path.write_bytes(native_image("windows"))
        exports = ["Name: " + name for name in release.check_exports.declared(release.ROOT / "engine/include/fbt.h")]
        for symbols, imports, backend in (
            (exports[:-1], ["Name: KERNEL32.DLL"], "cpu"),
            (exports, ["Name: KERNEL32.DLL", "Name: amdhip64_6.dll"], "hip"),
            (exports, ["Name: KERNEL32.DLL"], "hip"),
        ):
            with patch.object(release, "inspect_binary", side_effect=[symbols, imports]), self.assertRaises(ValueError):
                release.verify_native(path, "windows", backend)
        with self.assertRaises(game_runtime.GameError):
            release.verify_native(path, "linux", "cpu")

    def test_hip_packages_must_also_carry_the_nvidia_kernel(self):
        path = self.root / "native.dll"
        amd = b"hipblasSgemm gfx1030 fbt_advance_256 fbt_advance_512 fbt_advance_1024"
        nvidia = b"cuModuleLoadData .target sm_60"
        exports = ["Name: " + name for name in release.check_exports.declared(release.ROOT / "engine/include/fbt.h")]
        for kernels, backend, problem in ((amd + nvidia, "hip", None), (b"", "cpu", None),
                                          (amd, "hip", "CUDA"), (nvidia, "cpu", "CUDA"), (nvidia, "hip", "HIP")):
            path.write_bytes(native_image("windows") + kernels)
            with self.subTest(kernels=kernels, backend=backend), \
                    patch.object(release, "inspect_binary", side_effect=[exports, ["Name: KERNEL32.DLL"]]):
                if problem is None:
                    release.verify_native(path, "windows", backend)
                else:
                    with self.assertRaisesRegex(ValueError, f"{problem} kernel mismatch"):
                        release.verify_native(path, "windows", backend)

    def test_linux_rejects_embedded_search_path(self):
        path = self.root / "native.so"
        path.write_bytes(native_image("linux"))
        exports = ["T " + name for name in release.check_exports.declared(release.ROOT / "engine/include/fbt.h")]
        dynamic = ["(NEEDED) [libc.so.6]", "(RUNPATH) [build]"]
        with patch.object(release, "inspect_binary", side_effect=[exports, dynamic]), self.assertRaises(ValueError):
            release.verify_native(path, "linux", "cpu")

    def test_deterministic_archives(self):
        for target in install.TARGETS:
            stem = "FlyBrainTrauma-v" + self.version + "-" + target
            archives = []
            files = {"install.sh": b"shell", "NOTICE": b"license", "native/fbt_helper": b"helper"}
            for run in ("first", "second"):
                destination = self.root / run / target
                destination.mkdir(parents=True)
                archives.append(release.archive(destination, stem, files, {"target": target}))
            self.assertEqual(archives[0].read_bytes(), archives[1].read_bytes())
            if target.startswith("linux-"):
                with tarfile.open(archives[0]) as packed:
                    self.assertEqual(packed.getmember(stem + "/install.sh").mode, 0o755)
                    self.assertEqual(packed.getmember(stem + "/NOTICE").mtime, 0)
            else:
                with zipfile.ZipFile(archives[0]) as packed:
                    self.assertEqual(packed.getinfo(stem + "/install.sh").external_attr >> 16 & 0o777, 0o755)
                    self.assertEqual(packed.getinfo(stem + "/native/fbt_helper").external_attr >> 16 & 0o777, 0o755)
                    self.assertEqual(packed.getinfo(stem + "/NOTICE").date_time, (1980, 1, 1, 0, 0, 0))

    def test_installer_upgrade_and_rollback(self):
        self.evidence["symbols"] = ["FlyBrainTrauma.pdb"]
        (self.source / "symbols").mkdir()
        (self.source / "symbols/FlyBrainTrauma.pdb").write_bytes(b"symbols")
        self.stage()
        with patch.object(release, "verify_native"):
            release.assemble(self.source, self.version, "uncommitted", self.out, True)
            with self.assertRaises(ValueError):
                release.assemble(self.source, self.version, "uncommitted", self.out, True)
        suffix = ".tar.gz" if self.platform == "linux" else ".zip"
        prefix = f"FlyBrainTrauma-v{self.version}-{host_target()}"
        self.assertEqual({path.name for path in self.out.iterdir()},
                         {prefix + label + "-local" + suffix for label in ("", "-symbols")})
        for label in ("", "-symbols"):
            stem = prefix + label + "-local"
            path = self.out / (stem + suffix)
            if self.platform == "linux":
                with tarfile.open(path) as archive:
                    archive.extractall(self.root, filter="data")
            else:
                with zipfile.ZipFile(path) as archive:
                    archive.extractall(self.root)
            extracted = self.root / stem
            files = install.hashes(extracted, package=True)
            self.assertIn("LICENSE", files)
            self.assertIn("NOTICE", files)
            self.assertIn("licenses/CCMath.txt", files)
            self.assertEqual({name for name in files if name.endswith(".md")}, set() if label else {"README.md"})
            self.assertEqual("FlyBrainTrauma.pdb" in files, bool(label))
            self.assertEqual("install.py" in files, not label)
            self.assertEqual("FlyBrainTrauma/Data/" + self.graph.name in files, not label)
            self.assertTrue(json.loads((extracted / "build.json").read_text())["local"])
            self.assertEqual((extracted / "SHA256SUMS").read_text().splitlines(),
                             [f"{files[name]}  {name}" for name in sorted(files)])


if __name__ == "__main__":
    unittest.main()
