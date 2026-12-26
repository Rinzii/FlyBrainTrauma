import argparse
import gzip
import hashlib
import io
import json
import os
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path, PurePosixPath
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import package_release as package
from package_release import ROOT, bootstrap, hexadecimal, install, require


ROOTS = ("CMakeLists.txt", "Directory.Build.props", "LICENSE", "README.md", "assets", "engine", "plugin", "package", "release", "tools")
REPORTS = {"SHA256SUMS", "REVIEW.sha256", "RELEASE.md"}
PROJECT = "plugin/Server/FlyBrainTrauma.csproj"
VERSION_FIELDS = {
    "CMakeLists.txt": "project(FlyBrainTrauma VERSION {} LANGUAGES",
    "package/filelist.xml": 'modversion="{}"',
    PROJECT: "<Version>{}</Version>",
    "plugin/Client/FlyBrainTrauma.Client.csproj": "<Version>{}</Version>",
    "plugin/Core/FlyBrainTrauma.Core.csproj": "<Version>{}</Version>",
}


def version_number(version):
    install.mod_version(version)
    fields = version.removeprefix("v").partition("+rev.")[0].partition("-main.")[0].split(".")
    require(len(fields) == 3 and all(f.isascii() and f.isdecimal() and str(int(f)) == f for f in fields),
            "Expected vX.Y.Z")
    return tuple(map(int, fields))


def stamp_main(files, version):
    if "-main." not in version:
        return
    base = ".".join(map(str, version_number(version)))
    original = ElementTree.fromstring(files[PROJECT]).findtext(".//Version", "")
    require(".".join(original.split(".")[:3]) == base, "Main version differs from the plugin project")
    numeric = install.mod_version(version)
    for name, field in VERSION_FIELDS.items():
        old = field.format(original).encode()
        require(files[name].count(old) == 1, f"Expected version {original} in {name}")
        files[name] = files[name].replace(old, field.format(numeric).encode())


def git(folder, *args):
    return subprocess.check_output(["git", "--no-optional-locks", "-C", folder, *args],
                                   env=dict(os.environ, GIT_NO_LAZY_FETCH="1"))


def project_source(name):
    path = PurePosixPath(name)
    if any(part.startswith(".") or part.lower() in {"obj", "bin", "private", "out", "cache", "build"}
           for part in path.parts):
        return False

    if name in {"CMakeLists.txt", "Directory.Build.props", "LICENSE", "README.md", "release/NOTICE", "engine/CMakeLists.txt", "tools/CMakeLists.txt",
                "assets/malecns-v1.0.fbg.gz", "package/PluginInfo.xml", "package/filelist.xml",
                "package/dialogue/lines.tsv", "tools/bench/FrameRecorder.cs"}:
        return True

    if name in bootstrap.DEPENDENCIES:
        return True

    if name.startswith(("engine/src/", "engine/include/", "engine/tests/", "engine/vendor/")):
        return path.suffix in {".c", ".cpp", ".h", ".hpp", ".mm", ".metal", ".hip", ".cuda", ".exports", ".inc"}
    if name.startswith("engine/cmake/"):
        return path.suffix == ".cmake"
    if name.startswith(("plugin/Core/", "plugin/Server/", "plugin/Client/", "plugin/Shared/", "plugin/Tests/")):
        return path.suffix in {".cs", ".csproj"}
    if path.parent.as_posix() in {"tools/bench", "tools/approach", "tools/convert", "tools/scenario"}:
        return path.suffix in {".cpp", ".hpp"}
    if path.parent.as_posix() == "tools/scripts":
        return path.name in {"build_kernel.py", "check_exports.py", "game_runtime.py", "package.py",
                             "test_game_runtime.py", "test_package.py"}
    if path.parent.as_posix() == "tools/ci/client":
        return path.suffix in {".cs", ".csproj"}
    if path.parent.as_posix() in {"tools/ci", "tools/install"}:
        return path.suffix in {".py", ".ps1", ".sh"}

    return path.parent.as_posix() == "release/licenses" and path.suffix == ".txt"


def git_sources(folder, revision, select):
    listing = git(folder, "ls-tree", "-rz", revision).decode().split("\0")
    objects = {}
    for entry in filter(None, listing):
        header, name = entry.split("\t", 1)
        if select(name):
            mode, kind, digest = header.split()
            require(kind == "blob" and mode in ("100644", "100755"), f"Unsupported source entry {name}")
            package.require_revision(digest)
            objects[name] = digest
    request = "".join(digest + "\n" for digest in objects.values()).encode()
    blobs = subprocess.check_output(["git", "--no-optional-locks", "-C", folder, "cat-file", "--batch"],
                                    input=request, env=dict(os.environ, GIT_NO_LAZY_FETCH="1"))
    stream = io.BytesIO(blobs)
    files = {}
    for name, digest in objects.items():
        actual, kind, size = stream.readline().decode().split()
        require((actual, kind) == (digest, "blob"), f"Missing Git blob for {name}")
        files[name] = stream.read(int(size))
        require(stream.read(1) == b"\n", f"Truncated source file {name}")
    return files


def verify_source_assets(files):
    archives = {"assets/malecns-v1.0.fbg.gz": bootstrap.GRAPH_ARCHIVE_SHA256, **bootstrap.DEPENDENCIES}
    for name, digest in archives.items():
        require(name in files and hashlib.sha256(files[name]).hexdigest() == digest, f"Wrong source archive {name}")


def source_files(version, revision, local):
    package.require_revision(revision, local)
    if local:
        bootstrap.check_checkout()
        names = git(ROOT, "ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", *ROOTS)
        files = {}
        for name in filter(project_source, names.decode().split("\0")):
            install.plain(ROOT / name, directory=False)
            files[name] = (ROOT / name).read_bytes()
    else:
        require(git(ROOT, "rev-parse", "HEAD").decode().strip() == revision, "Checkout revision mismatch")
        files = git_sources(ROOT, revision, project_source)

    required = {"CMakeLists.txt", "Directory.Build.props", "LICENSE", "README.md", "assets/malecns-v1.0.fbg.gz", "engine/CMakeLists.txt",
                "engine/include/fbt.h", "engine/src/runtime.cpp", "tools/CMakeLists.txt", "tools/ci/build.py",
                "tools/ci/bootstrap.py", "tools/ci/client/ClientSmoke.csproj", "tools/ci/client/Program.cs",
                "tools/install/install.py", "tools/scripts/game_runtime.py",
                "tools/scripts/build_kernel.py", "engine/cmake/Metal.cmake", "engine/src/sparse.metal",
                "tools/scripts/package.py", "package/PluginInfo.xml", "package/filelist.xml", "release/NOTICE",
                "plugin/Core/FlyBrainTrauma.Core.csproj", "plugin/Server/FlyBrainTrauma.csproj",
                "plugin/Client/FlyBrainTrauma.Client.csproj", "plugin/Tests/FlyBrainTrauma.Tests.csproj"}
    require(required <= files.keys(), f"Missing sources {sorted(required - files.keys())}")
    verify_source_assets(files)
    stamp_main(files, version)

    identity = {"version": version, "revision": revision, "local": local, "dependencies": bootstrap.DEPENDENCIES}
    files["source.json"] = (json.dumps(identity, sort_keys=True, indent=2) + "\n").encode()
    files["SHA256SUMS"] = package.checksum(files)
    return files


def source_archive(path, files):
    stem = path.name.removesuffix(".tar.gz")
    with path.open("xb") as raw, gzip.GzipFile(filename="", fileobj=raw, mode="wb", mtime=0) as stream, \
            tarfile.open(fileobj=stream, mode="w") as archive:
        for name in sorted(files):
            member = tarfile.TarInfo(stem + "/" + name)
            member.size = len(files[name])
            member.mode = 0o755 if name.endswith(".sh") else 0o644
            archive.addfile(member, io.BytesIO(files[name]))


def read_archive(path):
    stem = path.name.removesuffix(".tar.gz").removesuffix(".zip")
    files = {}
    seen = set()

    def add(name, content):
        root, separator, relative = name.partition("/")
        require(root == stem and separator and relative.casefold() not in seen, f"Unexpected archive member {name}")
        for part in relative.split("/"):
            install.check_name(part)
        seen.add(relative.casefold())
        files[relative] = content

    if path.suffix == ".zip":
        with zipfile.ZipFile(path) as archive:
            for member in archive.infolist():
                require(stat.S_ISREG(member.external_attr >> 16), "Expected regular ZIP file")
                add(member.filename, archive.read(member))
    else:
        with gzip.open(path, "rb") as stream, tarfile.open(fileobj=stream, mode="r|") as archive:
            for member in archive:
                require(member.isfile(), "Expected regular tar file")
                add(member.name, archive.extractfile(member).read())
            stream.read()
    expected = files.pop("SHA256SUMS", None)
    require(expected == package.checksum(files), f"Checksum mismatch in {path.name}")
    return files


def validate_archive(path, version, revision, local, target, symbols, *, skip_tests=False):
    files = read_archive(path)
    encoded = files.pop("build.json")
    build = json.loads(encoded)
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        (root / "evidence.json").write_text(json.dumps(build["evidence"]), encoding="utf-8")
        expected = package.metadata(root, version, revision, local, skip_tests=skip_tests)
        require(expected["target"] == target and encoded == (json.dumps(expected, indent=2, sort_keys=True) + "\n").encode(),
                f"Incorrect build metadata in {path.name}")
        documents = package.documents(build)
        if symbols:
            documents = package.notices(documents)
        for name, content in documents.items():
            actual = files.pop(name, None)
            if local and actual is None and name.startswith("licenses/") and Path(name).name not in package.required_licenses(build):
                continue
            require(actual and (local or actual == content), f"Unmatched {name} in {path.name}")
        folder = root / "symbols" if symbols else root
        for name, content in files.items():
            destination = folder / name
            destination.parent.mkdir(parents=True, exist_ok=True)
            with destination.open("xb") as stream:
                stream.write(content)
        if symbols:
            require(package.symbol_files(root, build), "Empty symbol archive")
        else:
            package.validate_mod(root, build, {name: hashlib.sha256(content).hexdigest() for name, content in files.items()})
    return build


def collect(folder, version, revision, local, expected_targets, reports=(), *, skip_tests=False):
    install.plain(folder)
    names = {p.name for p in folder.iterdir()}
    for name in names:
        install.plain(folder / name, directory=False)
    names.difference_update(reports)
    packages = {}
    for target in bootstrap.TARGETS:
        stem = f"FlyBrainTrauma-v{version}-{target}"
        suffix = ("-local" if local else "") + (".tar.gz" if target.startswith("linux-") else ".zip")
        binary = stem + suffix
        if binary not in names:
            continue
        names.remove(binary)
        build = validate_archive(folder / binary, version, revision, local, target, False, skip_tests=skip_tests)
        packages[target] = build

        if build["evidence"]["symbols"]:
            symbols = stem + "-symbols" + suffix
            require(symbols in names, f"Missing {symbols}")
            names.remove(symbols)
            symbol_build = validate_archive(folder / symbols, version, revision, local, target, True, skip_tests=skip_tests)
            require(symbol_build == build, f"Mismatched symbol metadata for {target}")

    require(not names, f"Unexpected files {sorted(names)}")
    require(packages, "No validated binary packages")
    if expected_targets is not None:
        require(sorted(packages) == sorted(expected_targets.split(",")), "Package targets differ from the requested list")
    return packages


def changes(version, revision, local):
    if local:
        return "Local preview. Uncommitted source files can differ from those used to build the archives."
    require(git(ROOT, "rev-parse", "--is-shallow-repository").strip() == b"false", "Fetch full release history")
    tags = git(ROOT, "tag", "--merged", revision, "--list", "v*").decode().splitlines()
    previous = {}
    current = version_number(version), 65535 if "-main." in version else int(version.partition("+rev.")[2] or 0)
    for tag in tags:
        if "-main." in tag:
            continue
        try:
            number = version_number(tag), int(tag.partition("+rev.")[2] or 0)
        except ValueError:
            continue
        if number < current:
            previous[number] = tag
    if not previous:
        return "First tagged release. The crew simulation and HUD ship in one mod. The installer can migrate separate HUD settings."
    baseline = previous[max(previous)]
    subjects = git(ROOT, "log", "--reverse", "--no-merges", "--format=%s", f"{baseline}..{revision}",
                   "--", *ROOTS).decode().splitlines()
    return f"Since {baseline}\n\n" + ("\n".join("- " + s for s in subjects) or "No changes to the distributed components.")


def notes(version, revision, local, packages):
    game = next(iter(packages.values()))["game_version"]
    lines = [f"# FlyBrainTrauma v{version}", "", f"Barotrauma {game}  ", f"Revision {revision}", "",
             "## Changes", "", changes(version, revision, local), "", "## Packages", "",
             "| Target | Backend | CTest | Managed | GPU |", "| --- | --- | ---: | ---: | --- |"]
    for target, build in sorted(packages.items()):
        evidence = build["evidence"]
        if evidence.get("tests") == "skipped":
            gpu = "CPU only" if build["backend"] == "cpu" else "GPU unverified"
            lines.append(f"| {target} | {build['backend']} | Skipped | Skipped | {gpu} |")
            continue

        gpu = "Physical device tested" if evidence["hardware"] else "GPU unverified"
        if build["backend"] == "cpu":
            gpu = "CPU only"
        elif not evidence["hardware"] and evidence["validation"]["auto"]["backend"] == 1:
            gpu = "CPU fallback only, GPU unverified"
        lines.append(f"| {target} | {build['backend']} | {evidence['ctest']} | {sum(evidence['dotnet'].values())} | {gpu} |")

    mac = packages.get("macos-arm64", {}).get("evidence", {})
    if mac.get("game_platform") == "mac":
        references = ("The plugins were built with the x64 game assemblies." if mac.get("tests") == "skipped"
                      else "Plugin checks used the x64 game assemblies.")
        lines.extend(["", f"Mac ARM64 requires an ARM64 game. {references} "
                      "Use macos-x64 for the x64 game, including under Rosetta."])

    omitted = sorted(set(bootstrap.TARGETS) - packages.keys())
    if omitted:
        lines.extend(["", "No package validated for this release on " + ", ".join(omitted) + "."])
    lines.extend(["", "## Requirements", "", "Use a matching licensed game installation. The installer uses Python 3.11 or newer."])
    if any(target.startswith("macos-") for target in packages):
        lines.append("Mac packages require macOS 27 or newer.")
    if any(build["backend"] == "hip" for build in packages.values()):
        lines.append("HIP acceleration requires an AMD gfx1030 GPU with a compatible driver and HIP 6 runtime.")
        lines.append("CUDA acceleration requires an NVIDIA Pascal or newer GPU with a compatible driver.")

    lines.extend(["", "See README.md for installation instructions and NOTICE for third-party licenses.", ""])

    return "\n".join(lines).encode()


def manifest(directory):
    return "".join(f"{install.sha256(path)}  {path.name}\n" for path in sorted(directory.iterdir())
                   if path.name not in {"REVIEW.sha256", "SHA256SUMS"}).encode()


def review(folder, digest):
    install.plain(folder)
    for path in folder.iterdir():
        install.plain(path, directory=False)
    checksums = manifest(folder)
    require((folder / "SHA256SUMS").read_bytes() == checksums, "Bundle checksum mismatch")
    require(hashlib.sha256(checksums).hexdigest() == digest and
            (folder / "REVIEW.sha256").read_bytes() == f"{digest}  SHA256SUMS\n".encode(), "Review digest mismatch")


def run(args, *, skip_tests=False):
    version_number(args.version)
    version = args.version.removeprefix("v")
    revision = args.revision
    package.require_revision(revision, args.local)
    label = "-local" if args.local else ""
    source_name = f"FlyBrainTrauma-v{version}-source{label}.tar.gz"
    if args.verify_only:
        review(args.input, args.digest)
        packages = collect(args.input, version, revision, args.local, args.expected_targets, REPORTS | {source_name},
                           skip_tests=skip_tests)
        body = notes(version, revision, args.local, packages)
        require((args.input / "RELEASE.md").read_bytes() == body, "Release notes differ")
        source = source_files(version, revision, args.local)
        source.pop("SHA256SUMS")
        require(read_archive(args.input / source_name) == source, "Source archive differs")
        return args.digest

    out = args.out
    install.plain(args.input)
    require(not out.exists() or not any(out.iterdir()), "Use a fresh output directory")
    out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out) as scratch:
        directory = Path(scratch)
        for archive in args.input.iterdir():
            install.plain(archive, directory=False)
            shutil.copyfile(archive, directory / archive.name)
        packages = collect(directory, version, revision, args.local, args.expected_targets, skip_tests=skip_tests)
        body = notes(version, revision, args.local, packages)
        source = source_files(version, revision, args.local)
        source_archive(directory / source_name, source)
        source.pop("SHA256SUMS")
        require(read_archive(directory / source_name) == source, "Source verification failed")
        (directory / "RELEASE.md").write_bytes(body)
        checksums = manifest(directory)
        (directory / "SHA256SUMS").write_bytes(checksums)
        digest = hashlib.sha256(checksums).hexdigest()
        (directory / "REVIEW.sha256").write_bytes(f"{digest}  SHA256SUMS\n".encode())
        review(directory, digest)
        for path in sorted(directory.iterdir()):
            os.link(path, out / path.name)
    return digest


def main():
    parser = argparse.ArgumentParser(allow_abbrev=False)
    parser.add_argument("--input", required=True, type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--version", required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--local", action="store_true")
    parser.add_argument("--skip-tests", action="store_true")
    parser.add_argument("--expected-targets")
    parser.add_argument("--verify-only", action="store_true")
    parser.add_argument("--digest")
    args = parser.parse_args()
    if args.verify_only:
        if args.out or not hexadecimal(args.digest, 64):
            parser.error("--verify-only requires --digest instead of --out")
    elif not args.out or args.digest:
        parser.error("Specify --out for assembly and reserve --digest for verification")
    print(run(args, skip_tests=args.skip_tests))


if __name__ == "__main__":
    main()
