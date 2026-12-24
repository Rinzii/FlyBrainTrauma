import argparse
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import release
from release import install, package, require


def stage(folder, out, version, revision, targets, digest):
    require(not install.plain(out, optional=True) or not any(out.iterdir()), "Use a fresh output directory")
    release.run(argparse.Namespace(input=folder, version=version, revision=revision, expected_targets=targets,
                                   digest=digest, local=False, verify_only=True))

    stem = "FlyBrainTrauma-v" + version.removeprefix("v")
    source = f"{stem}-source.tar.gz"
    content = {source: (folder / source).read_bytes()}
    for target in targets.split(","):
        suffix = ".tar.gz" if target.startswith("linux-") else ".zip"
        files = release.read_archive(folder / f"{stem}-{target}{suffix}")
        notices = package.notices(files)
        for name, body in files.items():
            if name.startswith("FlyBrainTrauma/"):
                name = name.removeprefix("FlyBrainTrauma/")
            elif name not in notices:
                continue

            require(content.setdefault(name, body) == body, f"Conflicting Workshop file {name} for {target}")

    out.mkdir(parents=True, exist_ok=True)
    for name, body in content.items():
        path = out / name
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("xb") as stream:
            stream.write(body)


def main():
    parser = argparse.ArgumentParser(allow_abbrev=False)
    parser.add_argument("--input", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--version", required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--targets", required=True)
    parser.add_argument("--digest", required=True)
    args = parser.parse_args()
    stage(args.input, args.out, args.version, args.revision, args.targets, args.digest)


if __name__ == "__main__":
    main()
