import argparse
import gzip
import hashlib
import json
import os
import platform
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
from pathlib import Path, PurePosixPath


ROOT = Path(__file__).resolve().parents[2]
DOWNLOADS = ROOT / "out/ci/downloads"
WORK = ROOT / "out/ci/bootstrap"
GRAPH = ROOT / "cache/malecns-v1.0.fbg"
GRAPH_SHA256 = "e42babb83e4db6b7a93dc57efa5d012dc2d4c328926f0b77d60df395c6d4c7a2"
GRAPH_ARCHIVE = ROOT / "assets/malecns-v1.0.fbg.gz"
GRAPH_ARCHIVE_SHA256 = "4ee5dfee8af14b01ffc2699a2479d60195839307dec46cf9b4ee9d3c4b5520f5"
ROCM = "rocm-6.4.2"
ROCM_HEADERS = (
    ("hip", "include", "27e3558ecafa9a7471441aabdd870648fa2619147caa721bd98514fa00d246c1"),
    ("clr", "hipamd/include", "6dca1ffff36dbf8665594a72b47b8dd0362f7ee446dea03961d8b5a639bf3ede"),
)
HIP_VERSION = """#pragma once
#define HIP_VERSION_MAJOR 6
#define HIP_VERSION_MINOR 4
#define HIP_VERSION_PATCH 43484
#define HIP_VERSION (HIP_VERSION_MAJOR * 10000000 + HIP_VERSION_MINOR * 100000 + HIP_VERSION_PATCH)
"""
TARGETS = ("windows-x64-cpu", "windows-x64-hip", "macos-x64", "macos-arm64", "linux-x64-cpu", "linux-x64-hip")
DEPENDENCIES = {
    "assets/dependencies/googletest.tar.gz": "880ea2ca404a7f98ff06488ee8b36f3244409264cf3be53533e8e584868651cd",
    "assets/dependencies/benchmark.tar.gz": "bab0451d45c77298ee138a6458d0204b6fa039c40b287e06bfb4915da394beee",
    "assets/dependencies/metal-cpp.tar.gz": "81b889435b3ec50adf87d9ff092862706d49c4f4231de945aef21c58fe5522aa",
}


def check_checkout() -> None:
    if (ROOT / ".git").exists():
        storage = subprocess.check_output(["git", "rev-parse", "--show-object-format"], cwd=ROOT, text=True)
        if storage.strip() != "sha256":
            raise ValueError("FlyBrainTrauma requires a SHA-256 Git checkout")


def dependencies(destination: Path) -> None:
    check_checkout()
    for name, digest in DEPENDENCIES.items():
        source = verify(ROOT / name, digest)
        prefix = source.name.removesuffix(".tar.gz")
        with tarfile.open(source, "r:gz") as archive:
            for member in archive:
                path = PurePosixPath(member.name)
                if (not member.isfile() or not path.is_relative_to(prefix) or ".." in path.parts
                        or "\\" in member.name or ":" in member.name):
                    raise ValueError(f"Invalid dependency entry: {member.name}")

                target = destination / path
                content = archive.extractfile(member).read()
                if target.is_file() and target.read_bytes() == content:
                    continue

                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(content)


def verify(path: Path, expected: str) -> Path:
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if digest != expected:
        raise ValueError(f"SHA-256 mismatch for {path}: expected {expected}, got {digest}")
    return path


def download(name: str, url: str, expected: str) -> Path:
    path = DOWNLOADS / name
    if path.exists():
        return verify(path, expected)

    DOWNLOADS.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=DOWNLOADS) as staging:
        archive = Path(staging) / name
        with urllib.request.urlopen(url, timeout=120) as response, archive.open("wb") as stream:
            shutil.copyfileobj(response, stream)
        verify(archive, expected).replace(path)
    return path


def program(name: str) -> Path:
    path = shutil.which(name)
    if path is None:
        raise FileNotFoundError(f"Required program not found: {name}")
    return Path(path).absolute()


def msvc_environment():
    if os.getenv("VSCMD_ARG_TGT_ARCH", "").lower() == "x64" and all(os.getenv(key) for key in ("INCLUDE", "LIB")):
        return

    installer = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio/Installer/vswhere.exe"
    installation = subprocess.check_output([
        installer, "-latest", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
        "-property", "installationPath", "-utf8",
    ], encoding="utf-8").strip()

    if not installation:
        raise RuntimeError("Install Visual Studio C++ x64 build tools and the Windows SDK")

    prompt = Path(installation) / "Common7/Tools/VsDevCmd.bat"
    command = f'call "{prompt}" -no_logo -host_arch=x64 -arch=x64 >nul && set'
    values = subprocess.check_output(f'"{os.environ["COMSPEC"]}" /d /u /s /c "{command}"', encoding="utf-16le")
    keys = {"INCLUDE", "LIB", "LIBPATH", "PATH", "VCINSTALLDIR", "VCTOOLSINSTALLDIR", "VSINSTALLDIR",
            "WINDOWSSDKDIR", "WINDOWSSDKVERSION", "UNIVERSALCRTSDKDIR", "UCRTVERSION", "VSCMD_ARG_TGT_ARCH"}
    environment = {}

    for line in values.splitlines():
        key, _, value = line.partition("=")

        if key.upper() in keys and value:
            environment[key.upper()] = value

    if environment.get("VSCMD_ARG_TGT_ARCH", "").lower() != "x64" or not {"INCLUDE", "LIB", "PATH"} <= environment.keys():
        raise RuntimeError("Visual Studio did not provide the x64 developer environment")

    os.environ.update(environment)


def windows_llvm() -> tuple[Path, Path]:
    if vc := os.getenv("VCINSTALLDIR"):
        llvm = Path(vc) / "Tools/Llvm/x64/bin"
        compiler = llvm / "clang-cl.exe"
        linker = llvm / "lld-link.exe"
        if compiler.is_file() and linker.is_file():
            return compiler, linker

    return program("clang-cl"), program("lld-link")


def windows_tools() -> list[str]:
    msvc_environment()
    compiler, linker = windows_llvm()
    return [
        f"-DCMAKE_C_COMPILER={compiler.as_posix()}", f"-DCMAKE_CXX_COMPILER={compiler.as_posix()}",
        f"-DCMAKE_LINKER={linker.as_posix()}",
        "-DCMAKE_C_COMPILER_TARGET=x86_64-pc-windows-msvc", "-DCMAKE_CXX_COMPILER_TARGET=x86_64-pc-windows-msvc",
        "-DCMAKE_DISABLE_FIND_PACKAGE_ZLIB=ON", "-DCXXFEATURECHECK_DEBUG=ON",
    ]


def hip_headers() -> list[Path]:
    headers = WORK / ROCM
    generated = headers / "generated"
    (generated / "hip").mkdir(parents=True, exist_ok=True)
    (generated / "hip/hip_version.h").write_text(HIP_VERSION, encoding="ascii", newline="\n")
    directories = [generated]
    for repo, include, checksum in ROCM_HEADERS:
        url = f"https://codeload.github.com/ROCm/{repo}/tar.gz/refs/tags/{ROCM}"
        source = download(f"{repo}-{ROCM}.tar.gz", url, checksum)
        prefix = PurePosixPath(f"{repo}-{ROCM}", include)
        with tarfile.open(source, "r:gz") as package:
            for member in package:
                path = PurePosixPath(member.name)
                if not path.is_relative_to(prefix) or member.isdir():
                    continue
                if not member.isfile() or ".." in path.parts or "\\" in member.name or ":" in member.name:
                    raise ValueError(f"Invalid HIP header entry: {member.name}")
                destination = headers / path
                destination.parent.mkdir(parents=True, exist_ok=True)
                with package.extractfile(member) as stream, destination.open("wb") as output:
                    shutil.copyfileobj(stream, output)
        directories.append(headers / prefix)
    return directories


def device_compiler(setting: str, device: str, names: tuple[str, ...]) -> Path:
    compiler = program(os.environ.get(setting, "clang++"))
    targets = subprocess.check_output([compiler, "--print-targets"], text=True)
    if not any(line.split()[0] in names for line in targets.splitlines() if line.strip()):
        raise RuntimeError(f"{compiler} lacks {device} support. Set {setting} to an {device}-capable clang++")
    return compiler


def hip_compiler() -> Path:
    return device_compiler("FBT_HIP_COMPILER", "AMDGPU", ("amdgcn", "amdgpu"))


def cuda_compiler() -> Path:
    return device_compiler("FBT_CUDA_COMPILER", "NVPTX", ("nvptx64",))


def configure(target: str) -> list[str]:
    if target not in TARGETS:
        raise ValueError(f"Unsupported CI target: {target}")
    host = {"win32": "windows", "linux": "linux", "darwin": "macos"}.get(sys.platform)
    if target.split("-")[0] != host or (host != "macos" and platform.machine().lower() not in ("x86_64", "amd64")):
        raise RuntimeError(f"{target} requires a matching runner, found {sys.platform} {platform.machine()}")

    flags = [f"-DPython3_EXECUTABLE={Path(sys.executable).as_posix()}", "-DCMAKE_CXX_SCAN_FOR_MODULES=OFF"]
    if host == "windows":
        flags.extend(windows_tools())
    else:
        flags.extend((f"-DCMAKE_C_COMPILER={program(os.environ.get('CC', 'clang')).as_posix()}",
                      f"-DCMAKE_CXX_COMPILER={program(os.environ.get('CXX', 'clang++')).as_posix()}"))
    if host == "macos":
        arch = "arm64" if target == "macos-arm64" else "x86_64"
        flags.extend((f"-DCMAKE_OSX_ARCHITECTURES={arch}", "-DCMAKE_OSX_DEPLOYMENT_TARGET=27.0", "-DFBT_ENABLE_METAL=ON"))

        if headers := os.environ.get("FBT_METAL_CPP"):
            flags.append(f"-DFBT_METAL_CPP={Path(headers).resolve().as_posix()}")

    if target.endswith("-hip"):
        compiler = hip_compiler()
        includes = ";".join(path.as_posix() for path in hip_headers())
        flags.extend(("-DFBT_ENABLE_HIP=ON", f"-DFBT_HIP_COMPILER={compiler.as_posix()}", f"-DFBT_HIP_HEADERS={includes}"))

        if os.environ.get("FBT_CUDA_COMPILER"):
            flags.extend(("-DFBT_ENABLE_CUDA=ON", f"-DFBT_CUDA_COMPILER={cuda_compiler().as_posix()}"))
    else:
        flags.append("-DFBT_ENABLE_HIP=OFF")
    return flags


def graph() -> Path:
    if GRAPH.exists():
        return verify(GRAPH, GRAPH_SHA256)

    verify(GRAPH_ARCHIVE, GRAPH_ARCHIVE_SHA256)
    GRAPH.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=GRAPH.parent) as staging:
        unpacked = Path(staging) / GRAPH.name
        with gzip.open(GRAPH_ARCHIVE, "rb") as stream, unpacked.open("wb") as output:
            shutil.copyfileobj(stream, output)
        verify(unpacked, GRAPH_SHA256).replace(GRAPH)
    return GRAPH


def main() -> None:
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--graph-only", action="store_true")
    mode.add_argument("--dependencies", nargs="?", type=Path, const=WORK / "dependencies")
    mode.add_argument("--target", choices=TARGETS)
    args = parser.parse_args()
    if args.dependencies:
        dependencies(args.dependencies)
        return

    path = graph()
    if args.graph_only:
        print(path)
    else:
        print(json.dumps(configure(args.target)))


if __name__ == "__main__":
    main()
