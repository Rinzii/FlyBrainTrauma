import argparse
import json
import os
import shutil
import subprocess
import sys
import time
import zipfile
from pathlib import Path
from xml.etree import ElementTree


sys.path.insert(0, str(Path(__file__).resolve().parent))

from package_release import ROOT, bootstrap, hexadecimal, require, require_revision
from release import PROJECT, VERSION_FIELDS, stamp_main, version_number


AMD_SDK = "rocm_sdk_core-7.2.1-py3-none-win_amd64.whl"
AMD_SHA256 = "f68989d48df71cbfc3cb68bf705dc37c0f56e9666feddb59a1a0f5ff7539fe1c"
NVIDIA_TOOLS = {
    "linux": ("cuda_nvcc-linux-x86_64-12.9.86-archive.tar.xz", "7a1a5b652e5ef85c82b721d10672fc9a2dbaab44e9bd3c65a69517bf53998c35"),
    "win32": ("cuda_nvcc-windows-x86_64-12.9.86-archive.zip", "227b109663b5e57d2718bcabb24a4ba0d9d4e52d958e327dc476f7c28691be85"),
}
NVIDIA_CARDS = ("sm_60", "sm_75", "sm_86", "sm_89", "sm_120")


def amd_compiler():
    url = f"https://repo.radeon.com/rocm/windows/rocm-rel-7.2.1/{AMD_SDK}"
    archive = bootstrap.download(AMD_SDK, url, AMD_SHA256)
    prefix = "_rocm_sdk_core/lib/llvm"
    with zipfile.ZipFile(archive) as sdk:
        for tool in ("clang++.exe", "clang.exe", "lld.exe"):
            sdk.extract(f"{prefix}/bin/{tool}", bootstrap.WORK)

        for name in sdk.namelist():
            if name.startswith(f"{prefix}/lib/clang/22/include/"):
                sdk.extract(name, bootstrap.WORK)
    return bootstrap.WORK / prefix / "bin/clang++.exe"


def windows_hip(probe=True):
    compiler = bootstrap.hip_compiler() if os.getenv("FBT_HIP_COMPILER") else amd_compiler()
    if probe:
        bootstrap.WORK.mkdir(parents=True, exist_ok=True)
        subprocess.run([sys.executable, "-I", "-B", "tools/scripts/build_kernel.py", compiler,
                        "engine/src/sparse.hip", bootstrap.WORK / "probe.inc"], check=True)

    with open(os.environ["GITHUB_ENV"], "a", encoding="utf-8") as stream:
        print(f"FBT_HIP_COMPILER={compiler}", file=stream)


def nvidia_assembler():
    name, checksum = NVIDIA_TOOLS[sys.platform]
    platform = "windows-x86_64" if sys.platform == "win32" else "linux-x86_64"
    url = f"https://developer.download.nvidia.com/compute/cuda/redist/cuda_nvcc/{platform}/{name}"
    archive = bootstrap.download(name, url, checksum)
    shutil.unpack_archive(archive, bootstrap.WORK, filter="data" if archive.suffix == ".xz" else None)
    folder = name.removesuffix(".tar.xz").removesuffix(".zip")
    return bootstrap.WORK / folder / "bin" / ("ptxas.exe" if sys.platform == "win32" else "ptxas")


def cuda():
    bootstrap.WORK.mkdir(parents=True, exist_ok=True)
    compiler = bootstrap.cuda_compiler()
    assembler = nvidia_assembler()
    subprocess.run([sys.executable, "-I", "-B", "tools/scripts/build_kernel.py", compiler,
                    "engine/src/sparse.cuda", bootstrap.WORK / "nvidia.inc"], check=True)
    for card in NVIDIA_CARDS:
        subprocess.run([assembler, "--gpu-name", card, "--output-file", bootstrap.WORK / f"{card}.cubin",
                        bootstrap.WORK / "nvidia.ptx"], check=True)

    with open(os.environ["GITHUB_ENV"], "a", encoding="utf-8") as stream:
        print(f"FBT_CUDA_COMPILER={compiler}", file=stream)


def output(**values):
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
        for key, value in values.items():
            print(f"{key}={value}", file=stream)


def command(*args):
    return subprocess.check_output(args, text=True).strip()


def downloads_pending(jobs, current):
    require(any(job["name"] == current for job in jobs), "Cannot identify the current Workshop build")

    for job in jobs:
        name = job["name"]
        if not name.startswith("Build ") or name == current or job["status"] != "in_progress":
            continue

        step = "Resume Barotrauma" if name < current else "Download Barotrauma"
        if not any(entry["name"] == step and entry["status"] == "completed" for entry in job.get("steps") or ()):
            return True

    return False


def wait_for_steam():
    run = os.environ["GITHUB_RUN_ID"]
    attempt = os.environ["GITHUB_RUN_ATTEMPT"]
    path = f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{run}/attempts/{attempt}/jobs"
    current = "Build " + " + ".join(os.environ["TARGETS"].split())

    errors = 0
    for _ in range(150):
        try:
            jobs = json.loads(command("gh", "api", path))["jobs"]
        except subprocess.CalledProcessError:
            errors += 1
            if errors == 3:
                raise
        else:
            if not downloads_pending(jobs, current):
                return

            errors = 0

        time.sleep(15)

    raise ValueError("Timed out waiting for the other Barotrauma downloads")


def version_at(revision, branch):
    require_revision(revision)
    if command("git", "rev-parse", "--verify", f"{revision}^{{commit}}") != revision:
        raise ValueError("Revision does not resolve to the expected SHA-256 commit")

    subprocess.run(["git", "merge-base", "--is-ancestor", revision, f"refs/remotes/origin/{branch}"], check=True)
    project = ElementTree.fromstring(command("git", "show", f"{revision}:{PROJECT}"))
    version = project.findtext(".//Version", "")
    if version.count(".") == 3:
        base, _, revision = version.rpartition(".")
        version = f"{base}+rev.{revision}"

    if version.partition("+rev.")[0] != ".".join(map(str, version_number(version))):
        raise ValueError("Expected a numeric version in the server project")
    return version


def release_matrix(selection, hip, metal):
    targets = [name.strip() for name in (selection or "macos-x64").split(",")]
    if len(set(targets)) != len(targets) or set(targets).difference(bootstrap.TARGETS):
        raise ValueError("Select distinct FBT_RELEASE_TARGETS from " + ", ".join(bootstrap.TARGETS))
    if {hip, metal}.difference({"", "true", "false"}):
        raise ValueError("Hardware gates accept true or false")
    include = []
    for target in targets:
        hardware = (target.endswith("-hip") and hip == "true") or (target.startswith("macos-") and metal == "true")
        label = target + ("-hardware" if hardware else "")
        include.append({"target": target, "label": label, "hardware": hardware})
    return {"include": include}


def workshop_version(version):
    immutable = os.environ["IMMUTABLE_RELEASE"]
    visibility = os.environ["VISIBILITY"]
    require(immutable in {"true", "false"} and visibility in {"listed", "unlisted"}, "Invalid Workshop options")
    if immutable == "true":
        require(int(version.partition("+rev.")[2] or 0) <= 32768, "Higher revisions are reserved for main")
        tag = f"v{version}"
        require(command("git", "tag", "--points-at", os.environ["GITHUB_SHA"], "--list", tag) == tag,
                f"Tag {tag} must point to this commit for an immutable release")
        return version

    require(visibility == "unlisted", "Main builds must be unlisted. Select a tagged release for listed uploads.")
    preview = version.partition("+rev.")[0] + "-main." + os.environ["GITHUB_RUN_NUMBER"]
    version_number(preview)
    return preview


def stamp():
    version = os.environ["VERSION"]
    if "-main." in version:
        files = {name: (ROOT / name).read_bytes() for name in VERSION_FIELDS}
        stamp_main(files, version)
        for name, content in files.items():
            (ROOT / name).write_bytes(content)


def plan(workshop=False):
    branch = os.environ["DEFAULT_BRANCH"]
    version = version_at(os.environ["GITHUB_SHA"], branch)
    expected = {"push": f"refs/tags/v{version}", "workflow_dispatch": f"refs/heads/{branch}"}
    if expected.get(os.environ["GITHUB_EVENT_NAME"]) != os.environ["GITHUB_REF"]:
        raise ValueError("Push the project version tag or dispatch from the default branch")

    if workshop:
        require(os.environ["GITHUB_REF"] == "refs/heads/main", "Dispatch Workshop builds from main")
        version = workshop_version(version)
        runners = {"windows": "windows-2025", "macos": "xcode-27", "linux": "ubuntu-26.04"}
        matrix = {"include": [
            {"runner": runner, "targets": [target for target in bootstrap.TARGETS if target.startswith(host + "-")]}
            for host, runner in runners.items() if os.environ[f"WORKSHOP_{host.upper()}"] == "true"
        ]}
        require(matrix["include"], "Select at least one Workshop platform")
        targets = ",".join(target for row in matrix["include"] for target in row["targets"])
    else:
        matrix = release_matrix(os.getenv("FBT_RELEASE_TARGETS"), os.getenv("FBT_REQUIRE_HIP_HARDWARE", ""),
                                os.getenv("FBT_REQUIRE_METAL_HARDWARE", ""))
        targets = ",".join(row["target"] for row in matrix["include"])

    output(version=version, matrix=json.dumps(matrix), targets=targets)


def review():
    run_id = os.environ["RELEASE_RUN"]
    digest = os.environ["REVIEW_DIGEST"]
    if (not run_id.isascii() or not run_id.isdecimal() or run_id.startswith("0")
            or not hexadecimal(digest, 64)):
        raise ValueError("Enter a release run ID and lowercase SHA-256 of SHA256SUMS")
    repository = os.environ["GITHUB_REPOSITORY"]
    branch = os.environ["DEFAULT_BRANCH"]
    path = f"repos/{repository}/actions/runs/{run_id}"
    run = json.loads(command("gh", "api", path))
    if (run["path"] != ".github/workflows/release.yml" or run["head_repository"]["full_name"] != repository
            or run["status"] != "completed" or run["conclusion"] != "success"):
        raise ValueError("Expected a successful release workflow from this repository")
    revision = run["head_sha"]
    version = version_at(revision, branch)
    tag = f"v{version}"
    if (run["event"], run["head_branch"]) not in (("workflow_dispatch", branch), ("push", tag)):
        raise ValueError("Expected a release from the default branch or matching tag")
    if command("git", "rev-parse", f"refs/tags/{tag}^{{commit}}") != revision:
        raise ValueError("Existing tag must point to the reviewed commit")
    artifacts = json.loads(command("gh", "api", path + "/artifacts?name=release-review"))["artifacts"]
    if len(artifacts) != 1 or artifacts[0]["expired"]:
        raise ValueError("Expected one unexpired release-review artifact")
    output(version=version, revision=revision, artifact=int(artifacts[0]["id"]))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    operations = {"plan": plan, "workshop": lambda: plan(workshop=True), "stamp": stamp, "wait-for-steam": wait_for_steam,
                  "review": review, "windows-hip": windows_hip, "windows-hip-compiler": lambda: windows_hip(probe=False),
                  "cuda": cuda}
    parser.add_argument("operation", choices=operations)
    operations[parser.parse_args().operation]()
