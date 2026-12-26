from __future__ import annotations

import contextlib
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
SCRIPTS = HERE.parent / "scripts"
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(SCRIPTS))

import game_runtime
import install
from test_game_runtime import make_game, native_image


def put(path: Path, content: bytes | str):
    path.parent.mkdir(parents=True, exist_ok=True)
    if isinstance(content, str):
        path.write_text(content, encoding="utf-8")
    else:
        path.write_bytes(content)


def sign(root: Path):
    files = install.hashes(root, package=True)
    put(root / "SHA256SUMS", "".join(f"{digest}  {name}\n" for name, digest in sorted(files.items())))


def make_package(root: Path, target: str, version: str = "0.1.7", *, backend: str | None = None):
    root.mkdir()
    platform, folder, rid, filename, default_backend = install.TARGETS[target]
    if backend is None:
        backend = default_backend
    put(root / "build.json", json.dumps({"target": target, "backend": backend, "version": version,
                                        "game_version": "1.15.41.0", "revision": "a" * 64, "local": False}))
    for name in ("install.py", "install.sh", "Install.ps1"):
        shutil.copy2(HERE / name, root / name)
    shutil.copy2(SCRIPTS / "game_runtime.py", root / "game_runtime.py")
    server = root / "FlyBrainTrauma" / folder / "Server"
    put(server / "runtimes" / rid / "native" / filename, native_image(platform))
    if platform == "mac":
        put(server / "runtimes" / rid / "native" / install.HELPER, native_image("mac-arm64", library=False))
    put(server / "FlyBrainTrauma.Core.dll", f"core {version}")
    put(server / "FlyBrainTrauma.deps.json", "{}")
    put(root / "FlyBrainTrauma/Data/malecns-v1.0.fbg", f"graph {version}")
    put(root / "FlyBrainTrauma/Data/regions.json", '{"Enabled":false}')
    for name in install.MODS:
        mod = root / name
        put(mod / "filelist.xml", f'<contentpackage name="{name}" modversion="{version}"/>')
        assemblies = []
        for side, dll in (("Server", "FlyBrainTrauma.dll"), ("Client", "FlyBrainTrauma.Client.dll")):
            relative = f"{folder}/{side}/{dll}"
            put(mod / relative, f"{side} {version}")
            assemblies.append(f'<MainAssemblyInfo assemblypath="%ModDir%/{relative}" platforms="{folder}" targets="{side}"/>')
        put(mod / "PluginInfo.xml", "<PluginInfos>" + "".join(assemblies) + "</PluginInfos>")
    sign(root)


def host_target():
    return {"darwin": "macos-x64", "linux": "linux-x64-cpu", "win32": "windows-x64-cpu"}[sys.platform]


class InstallerTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.temp = Path(directory.name).resolve()
        self.root = self.temp / "FlyBrain package"
        self.game = self.temp / "Game files"
        self.mods = self.game / "LocalMods"
        self.store = self.game / install.STORE
        self.target = host_target()
        self.platform = install.TARGETS[self.target][0]
        make_package(self.root, self.target)
        make_game(self.game, self.platform)
        self.game_args = ("--game-dir", str(self.game))
        self.idle = self.enterContext(patch.object(install, "check_idle"))
        self.legacy_mac = sys.platform == "darwin" and not install.supported_macos(install.platform.mac_ver()[0])
        if self.legacy_mac:
            self.enterContext(patch.object(install.platform, "mac_ver", return_value=("27.0", (), "arm64")))

    def invoke(self, *args, root=None):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            install.run(root or self.root, install.arguments(args))
        return output.getvalue()

    def old_mods(self):
        for name in install.DIRECTORIES:
            put(self.mods / name / "filelist.xml", f'<contentpackage name="{name}" modversion="0.1.6"/>')
            put(self.mods / name / "obsolete.dll", "old binary")
            put(self.mods / name / "settings.ini", "favorite=purple")
        put(self.mods / "FlyBrainTrauma/Data/regions.json", '{"Enabled":true}')
        put(self.mods / "FlyBrainTrauma/Brains/campaign/checkpoint.fbt", b"learned connections")
        put(self.mods / "FlyBrainOverlay/Config/window.xml", "<window/>")
        put(self.mods / "FlyBrainOverlay/Config/stale.dll", "old binary")
        put(self.mods / "FlyBrainTrauma/Saves/crew.save", b"campaign")

    def client_config(self, *names):
        packages = "".join(f'\r\n      <!--{name}-->\r\n      <package\r\n        path="LocalMods/{name}/filelist.xml" />'
                           for name in names)
        xml = ('\ufeff<config volume="50"><contentpackages><regularpackages>' + packages
               + '</regularpackages></contentpackages></config>')
        put(self.game / install.CONFIG, xml.encode())
        return xml.encode()

    def test_verify_all_targets_without_a_game_or_matching_host(self):
        for target in install.TARGETS:
            with self.subTest(target=target):
                root = self.temp / target
                make_package(root, target)
                self.assertIn(target, self.invoke("--verify-only", root=root))
        self.idle.assert_not_called()

    def test_metal_archives_are_mac_only_and_verification_is_host_independent(self):
        with patch.object(install.platform, "mac_ver", side_effect=AssertionError("host check in verify-only")):
            for target in install.TARGETS:
                with self.subTest(target=target):
                    root = self.temp / target
                    make_package(root, target, backend="metal")
                    if target.startswith("macos-"):
                        self.assertIn(target, self.invoke("--verify-only", root=root))
                    else:
                        with self.assertRaisesRegex(install.InstallError, "backend"):
                            self.invoke("--verify-only", root=root)
        self.idle.assert_not_called()

    def test_macos_27_required_for_cpu_and_metal_before_game_changes(self):
        with patch.object(install.sys, "platform", "darwin"), patch.object(install.platform, "machine", return_value="arm64"):
            for target in ("macos-x64", "macos-arm64"):
                game = self.temp / target
                make_game(game, install.TARGETS[target][0])
                for backend in ("cpu", "metal"):
                    root = self.temp / f"{target}-{backend}"
                    make_package(root, target, backend=backend)
                    for release in ("", "unknown", "26.9.9", "27.x", "27", "27.0.1", "28.2"):
                        with self.subTest(target=target, backend=backend, release=release), \
                                patch.object(install.platform, "mac_ver", return_value=(release, (), "arm64")):
                            if release in ("27", "27.0.1", "28.2"):
                                text = self.invoke("--game-dir", str(game), "--dry-run", root=root)
                                self.assertIn(f"macOS {release}", text)
                                self.assertIn(f"Package backend {backend}", text)
                            else:
                                with self.assertRaisesRegex(install.InstallError, "requires macOS 27"):
                                    self.invoke("--game-dir", str(game), root=root)
                self.assertFalse((game / "LocalMods").exists())
                self.assertFalse((game / install.STORE).exists())

    def test_old_macos_can_still_list_and_restore_backups(self):
        with patch.object(install.sys, "platform", "darwin"), patch.object(install.platform, "machine", return_value="arm64"), \
                patch.object(install.platform, "mac_ver", return_value=("26.4", (), "arm64")), \
                contextlib.redirect_stdout(io.StringIO()):
            for action in ("--rollback", "--recover", "--list-backups"):
                self.assertFalse(install.check_host("macos-arm64", install.arguments([action])))

    def test_launch_setting_defaults_to_automatic_discovery(self):
        for backend in ("cpu", "metal"):
            with patch.dict(os.environ, {}, clear=True), contextlib.redirect_stdout(io.StringIO()) as output:
                install.backend_info({"backend": backend})

            message = output.getvalue()
            self.assertIn("Launch setting FBT_BACKEND=auto", message)
            self.assertNotIn("This package is CPU only. Set FBT_BACKEND=cpu.", message)

    def test_metal_guidance_keeps_cpu_fallback_and_avoids_hip_probe(self):
        for requested in ("metal", "auto", "cpu", "hip", "unsupported"):
            with self.subTest(requested=requested), patch.dict(os.environ, {"FBT_BACKEND": requested}), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                install.backend_info({"backend": "metal"})
                text = output.getvalue()
                self.assertIn("Metal 4", text)
                self.assertIn("CPU fallback", text)
                self.assertIn("FBT_BACKEND=cpu", text)
                self.assertNotIn("HIP 6", text)
                self.assertEqual("does not include hip" in text, requested == "hip")
                self.assertEqual("cpu, auto, metal, cuda or hip" in text, requested == "unsupported")
        with patch.dict(os.environ, {"FBT_BACKEND": "metal"}), contextlib.redirect_stdout(io.StringIO()) as output:
            install.backend_info({"backend": "cpu"})
            self.assertIn("CPU only", output.getvalue())

    def test_hip_package_offers_cuda_too(self):
        for requested in ("hip", "cuda", "auto", "metal"):
            with self.subTest(requested=requested), patch.dict(os.environ, {"FBT_BACKEND": requested}), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                install.backend_info({"backend": "hip"})
                text = output.getvalue()
                self.assertIn("FBT_BACKEND=hip or cuda", text)
                self.assertIn("NVIDIA", text)
                self.assertEqual("does not include" in text, requested == "metal")

    def test_merged_release_requires_exact_client_and_server_entries(self):
        info = self.root / "FlyBrainTrauma/PluginInfo.xml"
        xml = info.read_text()
        for change in (xml.replace(".Client.dll", ".dll"), xml.replace('targets="Server"', 'targets="Client"'),
                       xml.replace("</PluginInfos>", xml.partition("<PluginInfos>")[2])):
            put(info, change)
            sign(self.root)
            with self.assertRaisesRegex(install.InstallError, "Expected one"):
                self.invoke("--verify-only")
        put(info, xml)
        put(self.root / "FlyBrainOverlay/filelist.xml", '<contentpackage name="FlyBrainOverlay"/>')
        sign(self.root)
        with self.assertRaisesRegex(install.InstallError, "Obsolete"):
            self.invoke("--verify-only")

    def test_corrupt_or_unlisted_package_fails_before_game_access(self):
        file = self.root / "FlyBrainTrauma/Data/malecns-v1.0.fbg"
        original = file.read_bytes()
        put(file, "changed")
        with self.assertRaisesRegex(install.InstallError, "Checksum mismatch"):
            self.invoke(*self.game_args)
        put(file, original)
        put(self.root / "FlyBrainTrauma/extra.dll", b"unlisted")
        with self.assertRaisesRegex(install.InstallError, "Unlisted file"):
            self.invoke(*self.game_args)
        self.assertFalse(self.mods.exists())
        self.assertFalse(self.store.exists())
        self.idle.assert_not_called()

    def test_noncanonical_manifest_entries_fail(self):
        manifest = self.root / "SHA256SUMS"
        contents = manifest.read_text(encoding="utf-8")
        digest = "1" * 64
        for line in ("invalid", "A" * 64 + "  file", contents.splitlines()[0], digest + "  SHA256SUMS",
                     digest + "  /outside", digest + "  ../outside", digest + "  fake\\windows",
                     digest + "  C:/outside", digest + "  config./bad", digest + "  CON.txt"):
            with self.subTest(line=line):
                put(manifest, contents + line + "\n")
                with self.assertRaises(install.InstallError):
                    self.invoke("--verify-only")

    def test_revision_is_checked_even_with_new_checksums(self):
        metadata = self.root / "build.json"
        build = json.loads(metadata.read_text())
        for revision in ("a" * 40, "0" * 64, "g" * 64, "uncommitted", None):
            with self.subTest(revision=revision):
                put(metadata, json.dumps(build | {"revision": revision}))
                sign(self.root)
                with self.assertRaisesRegex(install.InstallError, "SHA-256"):
                    self.invoke("--verify-only")

        put(metadata, json.dumps(build | {"revision": "uncommitted", "local": True}))
        sign(self.root)
        self.invoke("--verify-only")

    def test_wrong_binary_and_backend_even_with_new_hashes(self):
        platform, folder, rid, library, _ = install.TARGETS[self.target]
        binary = self.root / "FlyBrainTrauma" / folder / "Server/runtimes" / rid / "native" / library
        put(binary, native_image("linux" if platform != "linux" else "windows"))
        sign(self.root)
        with self.assertRaises(install.InstallError):
            self.invoke("--verify-only")
        metadata = self.root / "build.json"
        values = json.loads(metadata.read_text())
        values["backend"] = "hip"
        put(metadata, json.dumps(values))
        sign(self.root)
        with self.assertRaisesRegex(install.InstallError, "backend"):
            self.invoke("--verify-only")

    def test_mac_package_needs_an_arm64_helper(self):
        root = self.temp / "mac"
        make_package(root, "macos-x64")
        build = json.loads((root / "build.json").read_text())
        runtime = install.runtime_module(root)
        install.verify_layout(root, build, runtime)

        helper = root / "FlyBrainTrauma/Mac/Server/runtimes/osx-x64/native" / install.HELPER
        put(helper, native_image("mac", library=False))
        with self.assertRaises(install.InstallError):
            install.verify_layout(root, build, runtime)

        helper.unlink()
        with self.assertRaises((install.InstallError, OSError)):
            install.verify_layout(root, build, runtime)

    def test_custom_and_legacy_vdf_library_discovery(self):
        steam = self.temp / "Steam"
        library = self.temp / "More games"
        game = library / "steamapps/common/Barotrauma"
        make_game(game, self.platform)
        path = steam / "steamapps/libraryfolders.vdf"
        value = json.dumps(str(library), ensure_ascii=False)
        for item in (value, '{ "path" ' + value + ' "apps" { "602960" "1" } }'):
            put(path, '"LibraryFolders" { // custom \n "1" ' + item + " }")
            text = self.invoke("--steam-root", str(steam), "--dry-run")
            self.assertIn(str(game), text)
            self.assertFalse((game / install.STORE).exists())
        put(path, '"LibraryFolders" { "1" "incomplete')
        with self.assertRaises(install.InstallError):
            self.invoke("--steam-root", str(steam), "--dry-run")

    def respell(self, path: Path) -> Path:
        other = path.with_name(path.name.swapcase())
        if not other.exists():
            self.skipTest("Requires a case-insensitive file system")
        return other

    def test_discovery_counts_a_library_spelled_two_ways_once(self):
        steam = self.temp / "Steam"
        make_game(steam / "steamapps/common/Barotrauma", self.platform)
        put(steam / "steamapps/libraryfolders.vdf", '"LibraryFolders" { "0" ' + json.dumps(str(steam)) + " }")
        self.assertIn("Dry run", self.invoke("--steam-root", str(self.respell(steam)), "--dry-run"))

    def test_manifest_custom_install_name_duplicate_detection_and_override(self):
        steamapps = self.temp / "Steam/steamapps"
        first = steamapps / "common/Alternate Barotrauma"
        second = steamapps / "common/Barotrauma"
        put(steamapps / "appmanifest_602960.acf",
            '"AppState" { "name" "Barotrauma" "installdir" "Alternate Barotrauma" }')
        make_game(first, self.platform)
        with patch.object(install, "steam_roots", return_value=[steamapps]):
            self.assertIn(str(first), self.invoke("--dry-run"))
        make_game(second, self.platform)
        with self.assertRaisesRegex(install.InstallError, "Multiple installations"):
            self.invoke("--steam-root", str(steamapps))
        self.assertIn(str(second), self.invoke("--game-dir", str(second), "--dry-run"))

    def test_dedicated_server_and_bundle_layouts(self):
        server = self.temp / "Barotrauma Dedicated Server"
        make_game(server, self.platform, server_only=True)
        self.assertIn("Dedicated server", self.invoke("--server-dir", str(server / "DedicatedServer.dll"), "--dry-run"))
        with self.assertRaises(install.InstallError):
            self.invoke("--game-dir", str(server), "--dry-run")
        bundle = self.temp / "Barotrauma/Barotrauma.app"
        game = bundle / "Contents/MacOS"
        make_game(game, "mac")
        for path in (game, bundle, bundle.parent, game / "Barotrauma"):
            self.assertEqual(install.game_path(path), game)
        with self.assertRaises(install.InstallError):
            install.game_path(self.temp / "no game")

    def test_steam_deck_native_and_proton_require_compatible_builds(self):
        with patch.object(install.sys, "platform", "linux"), patch.object(install.platform, "machine", return_value="x86_64"):
            self.assertTrue(any(".var/app/com.valvesoftware.Steam" in path.as_posix() for path in install.steam_roots()))
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertTrue(install.check_host("windows-x64-cpu", install.arguments(["--proton"])))
                self.assertFalse(install.check_host("linux-x64-hip", install.arguments(["--native"])))
                for target, args in (("windows-x64-hip", []), ("windows-x64-cpu", ["--native"]),
                                     ("linux-x64-cpu", ["--proton"]), ("macos-arm64", [])):
                    with self.assertRaises(install.InstallError):
                        install.check_host(target, install.arguments(args))
        with patch.object(install.sys, "platform", "darwin"), patch.object(install.platform, "machine", return_value="x86_64"):
            with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout="0")):
                with self.assertRaises(install.InstallError):
                    install.check_host("macos-arm64", install.arguments([]))

    def test_game_version_and_architecture_mismatch_block_install(self):
        wrong = self.temp / "another game"
        make_game(wrong, self.platform, version="1.15.40.0")
        with self.assertRaises(install.InstallError):
            self.invoke("--game-dir", str(wrong))
        self.assertFalse((wrong / "LocalMods").exists())
        name = "DedicatedServer.exe" if self.platform == "windows" else "DedicatedServer"
        put(self.game / name, native_image("windows" if self.platform != "windows" else "linux", library=False))
        with self.assertRaises(install.InstallError):
            self.invoke(*self.game_args)
        self.assertFalse(self.mods.exists())

    def test_discovery_distinguishes_proton_from_native_steam_libraries(self):
        args = []
        for target in ("windows-x64-cpu", "linux-x64-cpu"):
            folder = self.temp / target
            make_package(folder, target)
            steam = self.temp / (target + "-Steam")
            make_game(steam / "steamapps/common/Barotrauma", install.TARGETS[target][0])
            args.extend(["--steam-root", str(steam)])
        with patch.object(install.sys, "platform", "linux"), patch.object(install.platform, "machine", return_value="x86_64"):
            proton = self.invoke(*args, "--proton", "--dry-run", root=self.temp / "windows-x64-cpu")
            native = self.invoke(*args, "--native", "--dry-run", root=self.temp / "linux-x64-cpu")
            self.assertIn("windows-x64-cpu-Steam", proton)
            self.assertNotIn("linux-x64-cpu-Steam", proton)
            self.assertIn("linux-x64-cpu-Steam", native)
            self.assertNotIn("windows-x64-cpu-Steam", native)

    def test_automatic_server_selection_rejects_damaged_client_by_default(self):
        library = self.temp / "Steam"
        folder = library / "steamapps/common/Barotrauma"
        make_game(folder, self.platform)
        (folder / "Barotrauma.dll").rename(folder / "client.missing")
        with self.assertRaises(install.InstallError):
            self.invoke("--steam-root", str(library), "--dry-run")
        dedicated = library / "steamapps/common/Barotrauma Dedicated Server"
        make_game(dedicated, self.platform, server_only=True)
        text = self.invoke("--steam-root", str(library), "--server-only", "--dry-run")
        self.assertIn(str(dedicated), text)

    def test_backend_probe_uses_the_same_environment_overrides_as_the_engine(self):
        runtime = self.temp / "sdk"
        for host, library in (("linux", "lib/libamdhip64.so.6"), ("win32", "bin/amdhip64_6.dll")):
            put(runtime / library, b"runtime")
            output = io.StringIO()
            with patch.object(install.sys, "platform", host), contextlib.redirect_stdout(output):
                with patch.dict(os.environ, {"FBT_BACKEND": "auto", "HIP_PATH": str(runtime)}):
                    install.backend_info({"backend": "hip"})
                    install.backend_info({"backend": "cpu"})
            self.assertIn(str(runtime / library), output.getvalue())
            self.assertIn("CPU only", output.getvalue())

    def test_running_game_or_server_blocks_mutation(self):
        for process in ("Barotrauma", "DedicatedServer", "C:\\Games\\Barotrauma.exe", "/a b/DedicatedServer.exe"):
            self.assertTrue(install.has_game_process([process], []))
        for command in ("dotnet /games/Barotrauma/DedicatedServer.dll", "wine64 C:\\Games\\Barotrauma.exe",
                        "proton run /games/Barotrauma/Barotrauma.exe"):
            self.assertTrue(install.has_game_process([], [command]))
        self.assertFalse(install.has_game_process(["BarotraumaTool"], ["sh install.sh --game-dir /games/Barotrauma"]))
        self.idle.side_effect = install.InstallError("running")
        with self.assertRaisesRegex(install.InstallError, "running"):
            self.invoke(*self.game_args)
        self.assertFalse(self.mods.exists())
        self.assertFalse(self.store.exists())

    def test_process_start_during_switch_requires_recovery_after_exit(self):
        self.old_mods()
        original = self.client_config("FlyBrainTrauma", "FlyBrainOverlay")
        before = install.hashes(self.mods)
        playing = install.InstallError("running")
        self.idle.side_effect = [None, None, None, playing, playing]
        with self.assertRaisesRegex(install.InstallError, "--recover"):
            self.invoke(*self.game_args)
        self.idle.side_effect = None
        self.invoke(*self.game_args, "--recover")
        self.assertEqual(before, install.hashes(self.mods))
        self.assertEqual(original, (self.game / install.CONFIG).read_bytes())

    def test_foreign_overlay_and_settings_collisions_abort_without_removal(self):
        self.old_mods()
        conflict = self.mods / "FlyBrainTrauma/Overlay/settings.ini"
        put(conflict, "keep")
        before = install.hashes(self.mods)
        with self.assertRaisesRegex(install.InstallError, "Conflicting user settings"):
            self.invoke(*self.game_args)
        self.assertEqual(before, install.hashes(self.mods))
        put(self.mods / "FlyBrainOverlay/filelist.xml", '<item name="FlyBrainOverlay"/>')
        with self.assertRaisesRegex(install.InstallError, "Unrecognized"):
            self.invoke(*self.game_args)
        self.assertEqual(conflict.read_text(), "keep")

    def test_upgrade_keeps_preferences_saves_and_learned_state_without_stale_binaries(self):
        self.old_mods()
        put(self.game / "config_player.xml", "<unchanged/>")
        put(self.game / "Saves/host.save", b"unchanged")
        put(self.mods / "OtherMod/untouched.dll", b"unchanged")
        external = self.temp / "Other brains/server/character/brain.fbt"
        put(external, b"external")
        before = install.hashes(self.game)
        text = self.invoke(*self.game_args, "--dry-run")
        self.assertIn("Dry run", text)
        self.assertEqual(before, install.hashes(self.game))
        self.assertFalse(self.store.exists())
        with patch.dict(os.environ, {"FBT_MEMORY_ROOT": str(external.parent)}):
            self.invoke(*self.game_args)
        self.assertEqual(external.read_bytes(), b"external")
        current = install.hashes(self.game)
        for name, digest in before.items():
            if name.endswith(("obsolete.dll", "stale.dll", "filelist.xml")):
                continue
            migrated = name.replace("LocalMods/FlyBrainOverlay/", "LocalMods/FlyBrainTrauma/Overlay/")
            self.assertEqual(current.get(migrated), digest, name)
        self.assertFalse((self.mods / "FlyBrainOverlay").exists())
        self.assertFalse((self.mods / "FlyBrainTrauma/Overlay/Config/stale.dll").exists())
        self.assertFalse((self.mods / "FlyBrainTrauma/obsolete.dll").exists())
        self.assertIn("already matches", self.invoke(*self.game_args))
        receipts = install.backups(self.store, "complete.json")
        self.assertEqual(len(receipts), 1)
        self.assertIn(receipts[0].name, self.invoke(*self.game_args, "--list-backups"))
        put(self.mods / "FlyBrainTrauma/Overlay/settings.ini", "changed by player")
        self.invoke(*self.game_args, "--rollback", receipts[0].name)
        self.assertTrue((self.mods / "FlyBrainTrauma/obsolete.dll").exists())
        self.assertEqual((self.mods / "FlyBrainOverlay/settings.ini").read_text(), "changed by player")
        self.invoke(*self.game_args, "--rollback")
        self.assertFalse((self.mods / "FlyBrainTrauma/obsolete.dll").exists())
        self.assertEqual((self.mods / "FlyBrainTrauma/Overlay/settings.ini").read_text(), "changed by player")

    def test_merge_and_rollback_restore_both_mods_and_exact_config(self):
        self.old_mods()
        before = install.hashes(self.mods)
        config = self.game / install.CONFIG
        original = self.client_config("OtherMod", "FlyBrainTrauma", "FlyBrainOverlay", "FlyBrainOverlayExtras")
        server = self.game / "serversettings.xml"
        put(server, "<serversettings/>")
        self.invoke(*self.game_args, "--dry-run")
        self.assertEqual(config.read_bytes(), original)
        self.invoke(*self.game_args)
        self.assertFalse((self.mods / "FlyBrainOverlay").exists())
        after = config.read_bytes()
        self.assertEqual(after, original.replace(
            b'\r\n      <!--FlyBrainOverlay-->\r\n      <package\r\n        path="LocalMods/FlyBrainOverlay/filelist.xml" />', b""))
        backup = install.backups(self.store, "complete.json")[0] / "previous"
        self.assertEqual((backup / install.CONFIG).read_bytes(), original)
        self.assertTrue((backup / "FlyBrainOverlay/obsolete.dll").is_file())
        put(server, '<serversettings changed="yes"/>')
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(install.hashes(self.mods), before)
        self.assertEqual(config.read_bytes(), original)
        self.assertEqual(server.read_bytes(), b'<serversettings changed="yes"/>')
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(config.read_bytes(), after)

    def test_changed_player_settings_and_other_packages_survive_rollback(self):
        self.old_mods()
        self.client_config("FlyBrainTrauma", "FlyBrainOverlay")
        self.invoke(*self.game_args)
        config = self.game / install.CONFIG
        edited = self.client_config("FlyBrainTrauma", "AddedMod").replace(b"50", b"62")
        put(config, edited)
        self.invoke(*self.game_args, "--rollback")
        merged = config.read_bytes()
        self.assertIn(b'path="LocalMods/FlyBrainOverlay/filelist.xml"', merged)
        self.assertIn(b'path="LocalMods/AddedMod/filelist.xml"', merged)
        self.assertIn(b'volume="62"', merged)
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(config.read_bytes(), edited)
        disabled = self.client_config("OtherMod")
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(config.read_bytes(), disabled)

    def test_only_legacy_enabled_leaves_main_disabled_and_can_restore(self):
        self.old_mods()
        config = self.game / install.CONFIG
        original = self.client_config("FlyBrainOverlay")
        self.invoke(*self.game_args)
        self.assertNotIn(b"FlyBrain", config.read_bytes())
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(config.read_bytes(), original)
        self.invoke(*self.game_args, "--rollback")
        put(config, '<config><contentpackages><regularpackages/></contentpackages></config>')
        self.invoke(*self.game_args, "--rollback")
        self.assertIn(b'path="LocalMods/FlyBrainOverlay/filelist.xml"', config.read_bytes())

    def test_only_exact_local_package_references_are_removed(self):
        self.old_mods()
        config = self.game / install.CONFIG
        legacy = b'<package path=".\\LocalMods\\FlyBrainOverlay\\filelist.xml"></package>'
        before = (b'<config><other>' + legacy + b'</other><contentpackages><regularpackages>'
                  b'<package path="WorkshopMods/FlyBrainOverlay/filelist.xml" />'
                  b'<!--preserved-->' + legacy + b'</regularpackages></contentpackages></config>')
        put(config, before)
        self.invoke(*self.game_args)
        self.assertEqual(config.read_bytes(), before.replace(b"<!--preserved-->" + legacy, b"<!--preserved-->"))

    def test_no_config_written_on_dedicated_server(self):
        server = self.temp / "Steam Dedicated"
        make_game(server, self.platform, server_only=True)
        put(server / "serversettings.xml", "<serversettings/>")
        put(server / "LocalMods/FlyBrainOverlay/filelist.xml", '<contentpackage name="FlyBrainOverlay"/>')
        args = ("--server-dir", str(server))
        self.invoke(*args)
        self.assertFalse((server / "LocalMods/FlyBrainOverlay").exists())
        self.assertFalse((server / install.CONFIG).exists())
        self.invoke(*args, "--rollback")
        self.assertTrue((server / "LocalMods/FlyBrainOverlay/filelist.xml").is_file())
        self.assertEqual((server / "serversettings.xml").read_bytes(), b"<serversettings/>")

    def test_malformed_player_config_aborts_before_switch(self):
        self.old_mods()
        before = install.hashes(self.mods)
        put(self.game / install.CONFIG, '<config><package path="LocalMods/FlyBrainOverlay/filelist.xml" />')
        with self.assertRaisesRegex(install.InstallError, "Cannot read"):
            self.invoke(*self.game_args)
        self.assertEqual(before, install.hashes(self.mods))

    def test_fresh_install_can_be_rolled_back_and_redone(self):
        self.invoke(*self.game_args)
        after = install.snapshot(self.mods)
        self.invoke(*self.game_args, "--rollback", "--dry-run")
        self.assertEqual(after, install.snapshot(self.mods))
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(install.snapshot(self.mods), dict.fromkeys(install.MODS))
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(after, install.snapshot(self.mods))

    def test_removing_fresh_install_clears_only_its_activation(self):
        self.invoke(*self.game_args)
        original = self.client_config("FlyBrainTrauma", "OtherMod")
        self.invoke(*self.game_args, "--rollback")
        config = self.game / install.CONFIG
        self.assertNotIn(b"FlyBrainTrauma", config.read_bytes())
        self.assertIn(b"OtherMod", config.read_bytes())
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(config.read_bytes(), original)

    def test_rollback_restores_exact_older_tree_without_new_defaults(self):
        put(self.mods / "FlyBrainTrauma/filelist.xml", '<contentpackage name="FlyBrainTrauma"/>')
        before = install.snapshot(self.mods)
        self.invoke(*self.game_args)
        self.invoke(*self.game_args, "--rollback")
        self.assertEqual(before, install.snapshot(self.mods))

    def test_interrupted_recovery_preserves_user_changes_for_manual_review(self):
        self.old_mods()
        real_move = install.move

        def interrupt(source, destination):
            if source == self.mods / "FlyBrainOverlay":
                put(self.mods / "FlyBrainTrauma/settings.ini", "last minute edit")
                raise OSError("write error")
            real_move(source, destination)

        with patch.object(install, "move", interrupt), self.assertRaises(install.InstallError):
            self.invoke(*self.game_args)
        self.assertEqual((self.mods / "FlyBrainTrauma/settings.ini").read_text(), "last minute edit")
        interrupted = install.hashes(self.game)
        with self.assertRaises(install.InstallError):
            self.invoke(*self.game_args, "--recover")
        self.assertEqual(interrupted, install.hashes(self.game))

    def test_corrupt_backup_and_invalid_id_do_not_touch_current_mods(self):
        self.old_mods()
        self.invoke(*self.game_args)
        current = install.snapshot(self.mods)
        backup = install.backups(self.store, "complete.json")[0]
        put(backup / "previous/FlyBrainTrauma/obsolete.dll", b"corrupt")
        with self.assertRaisesRegex(install.InstallError, "Checksum mismatch"):
            self.invoke(*self.game_args, "--rollback")
        with self.assertRaisesRegex(install.InstallError, "No matching backup"):
            self.invoke(*self.game_args, "--rollback", "../escape")
        self.assertEqual(current, install.snapshot(self.mods))

    def test_foreign_directory_and_symbolic_links_are_never_replaced(self):
        mod = self.mods / "FlyBrainTrauma"
        put(mod / "unrelated.dat", b"keep")
        with self.assertRaisesRegex(install.InstallError, "Unrecognized"):
            self.invoke(*self.game_args)
        self.assertEqual((mod / "unrelated.dat").read_bytes(), b"keep")
        try:
            (mod / "linked").symlink_to(self.root, target_is_directory=True)
        except OSError as error:
            self.skipTest(f"Cannot create symlinks ({error})")
        with self.assertRaisesRegex(install.InstallError, "link"):
            self.invoke(*self.game_args)
        (self.root / "linked").symlink_to(mod, target_is_directory=True)
        with self.assertRaisesRegex(install.InstallError, "link"):
            self.invoke("--verify-only")

    def test_interruption_recovery_at_each_directory_move(self):
        self.old_mods()
        config = self.client_config("FlyBrainTrauma", "FlyBrainOverlay")
        before = install.hashes(self.mods)
        real_move = install.move
        for point in range(1, 7):
            with self.subTest(point=point):
                count = 0

                def interrupt(source, destination):
                    nonlocal count
                    if destination.name != "pending.json":
                        count += 1
                        if count == point:
                            raise OSError("interrupted")
                    real_move(source, destination)

                with patch.object(install, "move", interrupt), self.assertRaisesRegex(OSError, "interrupted"):
                    self.invoke(*self.game_args)
                self.assertEqual(before, install.hashes(self.mods))
                self.assertEqual(config, (self.game / install.CONFIG).read_bytes())
                self.assertFalse(install.backups(self.store, "pending.json"))

    def test_hard_interruption_uses_persistent_recovery_record(self):
        self.old_mods()
        config = self.client_config("FlyBrainTrauma", "FlyBrainOverlay")
        before = install.hashes(self.mods)
        real_move = install.move

        def interrupt(source, destination):
            if destination == self.game / install.CONFIG:
                raise OSError("lost power")
            real_move(source, destination)

        with patch.object(install, "move", interrupt), patch.object(install, "recover", side_effect=OSError("offline")):
            with self.assertRaisesRegex(install.InstallError, "--recover"):
                self.invoke(*self.game_args)
        with self.assertRaisesRegex(install.InstallError, "--recover"):
            self.invoke(*self.game_args)
        interrupted = install.hashes(self.game)
        self.invoke(*self.game_args, "--recover", "--dry-run")
        self.assertEqual(interrupted, install.hashes(self.game))
        self.invoke(*self.game_args, "--recover")
        self.assertEqual(before, install.hashes(self.mods))
        self.assertEqual(config, (self.game / install.CONFIG).read_bytes())
        self.assertIn("No interrupted", self.invoke(*self.game_args, "--recover"))

    def test_backups_belong_to_the_folder_however_its_path_is_spelled(self):
        self.old_mods()
        before = install.hashes(self.mods)
        respelled = ("--game-dir", str(self.respell(self.game)))
        self.invoke(*self.game_args)
        self.assertIn("before install", self.invoke(*respelled, "--list-backups"))
        self.invoke(*respelled, "--rollback")
        self.assertEqual(before, install.hashes(self.mods))

        with patch.object(install, "verify_snapshot", side_effect=[None, None, OSError("lost power")]), \
                patch.object(install, "recover", side_effect=OSError("offline")):
            with self.assertRaisesRegex(install.InstallError, "--recover"):
                self.invoke(*self.game_args)
        self.assertNotEqual(before, install.hashes(self.mods))
        self.invoke(*respelled, "--recover")
        self.assertEqual(before, install.hashes(self.mods))

    def test_backups_copied_to_another_game_are_refused(self):
        self.invoke(*self.game_args)
        copy = self.temp / "Copied game"
        shutil.copytree(self.game, copy)
        with self.assertRaisesRegex(install.InstallError, "unrelated"):
            self.invoke("--game-dir", str(copy), "--rollback")

    def test_package_inside_local_mods_is_refused_however_its_path_is_spelled(self):
        self.mods.mkdir()
        nested = self.mods / "Extracted"
        self.root.rename(nested)
        for game in (self.game, self.respell(self.game)):
            with self.subTest(game=game.name), self.assertRaisesRegex(install.InstallError, "outside LocalMods"):
                self.invoke("--game-dir", str(game), "--dry-run", root=nested)

    def test_exclusive_lock(self):
        with install.locked(self.store), self.assertRaises(install.InstallError):
            self.invoke(*self.game_args)

    def exercise_shell(self, command: list[str], paths: list[str], dry: str, rollback: str):
        environment = os.environ.copy()
        if os.name == "posix":
            ps = self.temp / "process-fixture/ps"
            put(ps, '#!/bin/sh\nprintf "%s\\n" "$TEST_PROCESS"\n')
            ps.chmod(0o700)
            environment["PATH"] = str(ps.parent) + os.pathsep + environment["PATH"]

        def execute(*args, process="Steam", status=0):
            completed = subprocess.run(command + paths + list(args), cwd=self.temp, text=True, capture_output=True,
                                       env=environment | {"TEST_PROCESS": process}, timeout=90)
            self.assertEqual(completed.returncode, status, completed.stdout + completed.stderr)
            return completed.stdout + completed.stderr

        if self.legacy_mac:
            self.assertIn("requires macOS 27", execute(status=1))
            self.assertFalse(self.mods.exists())
            return
        if os.name == "posix":
            self.assertIn("Close Barotrauma", execute(process="DedicatedServer", status=1))
            self.assertFalse(self.mods.exists())
        self.assertIn("Dry run", execute(dry))
        self.assertFalse(self.mods.exists())
        execute()
        self.assertTrue((self.mods / "FlyBrainTrauma/filelist.xml").is_file())
        execute(rollback)
        self.assertEqual(install.snapshot(self.mods), dict.fromkeys(install.MODS))
        self.assertFalse((self.root / "__pycache__").exists())

    @unittest.skipUnless(os.name == "posix" and shutil.which("sh"), "Requires a POSIX shell")
    def test_shell_launcher(self):
        self.exercise_shell(["sh", str(self.root / "install.sh")], list(self.game_args), "--dry-run", "--rollback")

    @unittest.skipUnless(shutil.which("pwsh"), "Requires PowerShell")
    def test_powershell_launcher(self):
        self.exercise_shell(["pwsh", "-NoProfile", "-NonInteractive", "-File", str(self.root / "Install.ps1")],
                            ["-GameDir", str(self.game)], "-DryRun", "-Rollback")

    @unittest.skipUnless(shutil.which("pwsh"), "Requires PowerShell")
    def test_powershell_launcher_accepts_the_options_the_installer_prints(self):
        launcher = self.temp / "launcher"
        launcher.mkdir()
        shutil.copy2(self.root / "Install.ps1", launcher)
        put(launcher / "install.py", "import json, sys\nprint(json.dumps(sys.argv[1:]))\n")
        script = str(launcher / "Install.ps1")
        shell = ["pwsh", "-NoProfile", "-NonInteractive"]
        for options in (["--game-dir", "Game files", "--rollback", "20261223T1-ab"], ["--server-dir", "Game files", "--recover"],
                        ["--steam-root", "Game files", "--server-only", "--dry-run"], ["--list-backups"], ["--verify-only"]):
            quoted = " ".join(option if option.startswith("--") else f"'{option}'" for option in options)
            for command in ([*shell, "-File", script, *options], [*shell, "-Command", f"& '{script}' {quoted}"]):
                with self.subTest(command=command[3:]):
                    completed = subprocess.run(command, text=True, capture_output=True, timeout=90)
                    self.assertEqual(completed.returncode, 0, completed.stderr)
                    self.assertEqual(json.loads(completed.stdout), options)

        repeated = ["--steam-root", "first", "--steam-root", "second", "--rollback", "20261223T1-ab"]
        completed = subprocess.run([*shell, "-Command", f"& '{script}' {' '.join(repeated)}"], text=True, capture_output=True, timeout=90)
        self.assertEqual(json.loads(completed.stdout), repeated)
        completed = subprocess.run([*shell, "-Command", f"& '{script}' -Rollback ''"], text=True, capture_output=True, timeout=90)
        self.assertNotEqual(completed.returncode, 0, completed.stdout)


if __name__ == "__main__":
    unittest.main()
