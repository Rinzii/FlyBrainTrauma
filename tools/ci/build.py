import argparse
import json
import os
import shutil
import struct
import subprocess
import sys
from pathlib import Path
from xml.etree import ElementTree


ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "tools/ci"), str(ROOT / "tools/scripts")]

import bootstrap
import game_runtime
import package


def platform_for(target: str) -> str:
    if target == "macos-arm64":
        return "mac-arm64"
    if target == "macos-x64":
        return "mac"
    return target.split("-")[0]


def run(*command, env=None, capture=False):
    print("+", *command, flush=True)
    process = subprocess.run(command, cwd=ROOT, env=env, check=True, text=True,
                             stdout=subprocess.PIPE if capture else None)
    if capture:
        print(process.stdout, end="", flush=True)
        return process.stdout


def native_build(directory: Path, target: str, graph: Path, *, skip_tests: bool = False) -> Path:
    native = directory / "native"
    run("cmake", "-S", ROOT, "-B", native, "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release",
        "-DDOTNET_EXECUTABLE=OFF", f"-DFBT_GRAPH_PATH={graph.as_posix()}", *bootstrap.configure(target))
    targets = ("--target", "fbt") if skip_tests else ()
    run("cmake", "--build", native, "--parallel", "4", *targets)

    platform = platform_for(target)
    library = native / "engine" / game_runtime.PLATFORMS[platform][2]
    game_runtime.check_native(library, platform)
    return library


def ctest(directory: Path) -> int:
    report = directory / "ctest.xml"
    run("ctest", "--test-dir", directory / "native", "--output-on-failure", "--no-tests=error",
        "--output-junit", report, "--parallel", "2")
    cases = ElementTree.parse(report).findall("testcase")
    skipped = [case.get("name", "") for case in cases if case.get("status") != "run"]
    if not cases or any(not name.startswith("Amx.") for name in skipped):
        raise ValueError("CTest did not run the entire native suite")
    return len(cases) - len(skipped)


def capture_frames(path: Path) -> None:
    with path.open("xb") as capture:
        capture.write(b"FBTPLAY1")

        # Match BrainBatch.Submit so three frames span 100 steps.
        for frame in range(12):
            steps = (frame + 1) * 2000 // 60 // 4 * 4 - frame * 2000 // 60 // 4 * 4
            capture.write(struct.pack("<QIIIIQQ", frame, 1, steps, 2, 2, 401, 402))
            left, right = (1, 0) if frame < 6 else (0, 1)
            bearing = -30 if left else 30
            capture.write(struct.pack("<QQIHH6f", 1, 1, 1, 0, 3, 40, 150, bearing, 1, left, right))
            capture.write(struct.pack("<QQIHH6f", 2, 2, 1, 0, 2, 0, 0, 0, 0, right, left))
            capture.write(struct.pack("<IIIII", 1, 17, 3, 0, 0))
            capture.write(struct.pack("<IIIII", 2, 18, 0, 3, 0))


def replay(directory: Path, graph: Path, executable: Path) -> dict:
    capture = directory / "replay.bin"
    capture_frames(capture)
    runs = {}
    for mode in ("serial", "pool"):
        row = run(executable, graph, capture, mode, "live", capture=True).strip().split(",")
        if len(row) != 10 or row[:5] != [mode, "live", "2", "12", "400"] or int(row[5]) <= 0:
            raise ValueError(f"Incomplete {mode} replay")
        runs[mode] = tuple(map(int, row[5:8]))
    if runs["serial"] != runs["pool"]:
        raise ValueError("Serial and pooled spikes, commands or serialized states differ")
    spikes, commands, state = runs["serial"]
    return {"brains": 2, "frames": 12, "steps": 400, "spikes": spikes,
            "commands_fnv": f"{commands:016x}", "state_fnv": f"{state:016x}"}


def validate(executable: Path, graph: Path, backend: str, hardware: bool) -> dict:
    expected = {"cpu": {(1, 0)}, "auto": {"cpu": {(1, 1)}, "hip": {(1, 2), (1, 3)},
                "metal": {(4, 0), (1, 2), (1, 3)}}[backend]}
    if hardware:
        expected[backend] = {({"hip": 2, "metal": 4}[backend], 0)}

    checks = {}
    for mode, allowed in expected.items():
        env = os.environ.copy()
        if mode == "auto" and backend == "hip":
            env.update(HIP_VISIBLE_DEVICES="-1", ROCR_VISIBLE_DEVICES="-1", CUDA_VISIBLE_DEVICES="-1")

        flags = ["--learning", "--" + mode]
        if mode != "auto":
            flags.append("--matrix")

        lines = run(executable, graph, *flags, env=env, capture=True).splitlines()
        candidate = next(line for line in lines if line.startswith("candidate "))
        fields = dict(word.split("=", 1) for word in candidate.split() if "=" in word)
        stats = {key: int(fields[key]) for key in ("backend", "fallback", "spikes", "pairings", "dispatches")}

        if (stats["backend"], stats["fallback"]) not in allowed:
            raise ValueError(f"Unexpected {mode} backend or fallback")

        if (stats["backend"] != 1) != (stats["dispatches"] > 0):
            raise ValueError(f"Wrong dispatch count for {mode}")

        if not any(line.startswith("PASS ") and "lost_steps=0" in line.split() for line in lines):
            raise ValueError(f"Missing {mode} validation success")

        if mode != "auto" and not any(line.startswith(f"matrix backend={stats['backend']} ") and
                                      "spike_counts=exact" in line.split() for line in lines):
            raise ValueError(f"Missing {mode} matrix validation")

        checks[mode] = stats

    return checks


def dotnet_build(directory: Path, project: str | Path, output: str, *properties) -> Path:
    managed = directory / "managed"
    destination = managed / output
    run("dotnet", "build", ROOT / "plugin" / project, "-c", "Release",
        "--artifacts-path", managed, "-o", destination,
        f"-p:PathMap={managed}=/_/managed%2C{ROOT}=/_/repo", *properties)
    return destination


def dotnet_tests(directory: Path, graph: Path, library: Path, platform: str) -> dict:
    tests = dotnet_build(directory, "Tests", "tests") / "FlyBrainTrauma.Tests.dll"
    arch = game_runtime.PLATFORMS[platform][1].split("-")[-1]
    env = dict(os.environ, FBT_LIBRARY=str(library), FBT_GRAPH=str(graph))
    if platform == "mac" and Path("/usr/local/share/dotnet/x64/dotnet").is_file():
        env.setdefault("DOTNET_ROOT_X64", "/usr/local/share/dotnet/x64")

    reports = directory / "test-results"
    passed = {}
    for suite, condition in (("normal", "Process!=Fresh"), ("fresh", "Process=Fresh")):
        run("dotnet", "test", tests, "--filter", condition, "--results-directory", reports,
            "--logger", f"trx;LogFileName={suite}.trx", "--", f"RunConfiguration.TargetPlatform={arch}", env=env)
        counters = ElementTree.parse(reports / f"{suite}.trx").find(".//{*}Counters")
        if counters is None or int(counters.get("passed")) <= 0 or counters.get("passed") != counters.get("total"):
            raise ValueError(f"Managed {suite} suite did not pass in full")
        passed[suite] = int(counters.get("passed"))
    return passed


def build_mods(directory: Path, game: Path, version: str, platform: str, graph: Path, library: Path,
               mac_x64_references: bool = False, *, skip_tests: bool = False) -> list[Path]:
    property_arg = f"-p:GameDir={game}"
    server = dotnet_build(directory, "Server", "server", property_arg)
    client = dotnet_build(directory, "Client", "client", property_arg) / "FlyBrainTrauma.Client.dll"

    if not skip_tests:
        smoke = dotnet_build(directory, ROOT / "tools/ci/client", "smoke", property_arg, f"-p:ClientDll={client}")
        runtime = "dotnet"
        if package.reference_platform(platform, mac_x64_references) == "mac":
            x64 = Path(os.environ.get("DOTNET_ROOT_X64", "/usr/local/share/dotnet/x64")) / "dotnet"
            if x64.is_file():
                runtime = x64

        run(runtime, "--roll-forward", "LatestMajor", smoke / "ClientSmoke.dll", game, client)

    package.assemble(server, library, graph, ROOT / "package", directory / "mods", platform,
                     client_dll=client, game_dir=game, version=version, mac_x64_references=mac_x64_references)
    if platform == "mac":
        add_helper(directory / "mods", library.with_name("fbt_helper"))

    return [server / filename for filename in package.PLUGIN_FILES if filename.endswith(".dll")] + [client]


def add_helper(mods: Path, helper: Path) -> None:
    game_runtime.check_native(helper, "mac-arm64", library=False)
    root = mods / package.PACKAGE_NAME
    shutil.copy2(helper, root / "Mac/Server/runtimes/osx-x64/native" / helper.name)
    package.write_manifest(root)


def symbols(directory: Path, library: Path, assemblies: list[Path]) -> list[str]:
    files = [binary.with_suffix(".pdb") for binary in [library, *assemblies]]
    files.extend([library.with_name(library.name + suffix) for suffix in (".dSYM", ".debug")])
    output = directory / "symbols"
    staged = []
    for path in files:
        if path.exists():
            output.mkdir(exist_ok=True)
            if path.is_dir():
                shutil.copytree(path, output / path.name)
            else:
                shutil.copy2(path, output / path.name)
            staged.append(path.name)
    return staged


def main(argv=None) -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--target", choices=bootstrap.TARGETS, required=True)
    parser.add_argument("--game-dir", type=Path)
    parser.add_argument("--mac-x64-references", action="store_true")
    tests = parser.add_mutually_exclusive_group()
    tests.add_argument("--hardware", action="store_true")
    tests.add_argument("--skip-tests", action="store_true")
    parser.add_argument("--out", type=Path, default=ROOT / "out/ci")
    parser.add_argument("--graph", type=Path, default=bootstrap.GRAPH)
    args = parser.parse_args(argv)
    backend = "metal" if args.target.startswith("macos-") else args.target.split("-")[-1]

    if args.hardware and backend == "cpu":
        parser.error("--hardware requires a HIP or Metal target")

    if args.mac_x64_references and not args.game_dir:
        parser.error("--mac-x64-references requires --game-dir")

    if args.skip_tests and not args.game_dir:
        parser.error("--skip-tests requires --game-dir")

    platform = platform_for(args.target)
    game_platform = package.reference_platform(platform, args.mac_x64_references)
    version = None
    if args.game_dir:
        args.game_dir = args.game_dir.resolve()
        project = ElementTree.parse(ROOT / "plugin/Server/FlyBrainTrauma.csproj")
        version = project.find(".//AssemblyMetadata[@Include='GameVersion']").attrib["Value"]
        game_runtime.verify(args.game_dir, game_platform, version)

    graph = args.graph.resolve()
    graph = bootstrap.graph() if graph == bootstrap.GRAPH else bootstrap.verify(graph, bootstrap.GRAPH_SHA256)
    directory = args.out.resolve() / args.target
    directory.mkdir(parents=True)
    if graph.name != bootstrap.GRAPH.name:
        shutil.copy2(graph, directory / bootstrap.GRAPH.name)
        graph = directory / bootstrap.GRAPH.name

    library = native_build(directory, args.target, graph, skip_tests=args.skip_tests)
    evidence = {
        "target": args.target, "platform": platform, "game": version,
        "graph_sha256": bootstrap.GRAPH_SHA256, "native_sha256": package.sha256(library),
        "backend": backend,
    }

    if args.skip_tests:
        evidence["tests"] = "skipped"
    else:
        evidence["ctest"] = ctest(directory)
        tools = directory / "native/tools"
        suffix = ".exe" if platform == "windows" else ""
        evidence["replay"] = replay(directory, graph, tools / ("fbt_replay" + suffix))
        evidence["validation"] = validate(tools / ("fbt_validate" + suffix), graph, backend, args.hardware)
        evidence["dotnet"] = dotnet_tests(directory, graph, library, platform)
        evidence["hardware"] = args.hardware

    assemblies = []
    if args.game_dir:
        assemblies = build_mods(directory, args.game_dir, version, platform, graph, library, args.mac_x64_references,
                                skip_tests=args.skip_tests)

    evidence["symbols"] = symbols(directory, library, assemblies)
    evidence["mods"] = bool(assemblies)

    if game_platform != platform:
        evidence["game_platform"] = game_platform

    with (directory / "evidence.json").open("x", encoding="utf-8", newline="\n") as report:
        report.write(json.dumps(evidence, indent=2) + "\n")


if __name__ == "__main__":
    main()
