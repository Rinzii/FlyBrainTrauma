import argparse
import json
import sys
from pathlib import Path
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import release
from release import install, package, require


def merge_mac_dependencies(first, second, version):
    core = "FlyBrainTrauma.Core/" + install.mod_version(version)
    left, right = json.loads(first), json.loads(second)
    left_core = left["targets"][".NETCoreApp,Version=v8.0"][core]
    right_core = right["targets"][".NETCoreApp,Version=v8.0"][core]
    runtimes = left_core.pop("runtimeTargets") | right_core.pop("runtimeTargets")
    require(left == right, "Conflicting Workshop file Mac/Server/FlyBrainTrauma.deps.json")
    left_core["runtimeTargets"] = runtimes

    return (json.dumps(left, indent=2, sort_keys=True) + "\n").encode()


def stage(folder, out, version, revision, targets, digest, *, skip_tests=False):
    require(not install.plain(out, optional=True) or not any(out.iterdir()), "Use a fresh output directory")
    release.run(argparse.Namespace(input=folder, version=version, revision=revision, expected_targets=targets,
                                   digest=digest, local=False, verify_only=True), skip_tests=skip_tests)

    version = version.removeprefix("v")
    stem = "FlyBrainTrauma-v" + version
    source = f"{stem}-source.tar.gz"
    platforms = set(targets.split(","))
    content = {source: (folder / source).read_bytes()}
    for target in sorted(platforms):
        if target.endswith("-cpu") and target.removesuffix("-cpu") + "-hip" in platforms:
            continue

        suffix = ".tar.gz" if target.startswith("linux-") else ".zip"
        files = release.read_archive(folder / f"{stem}-{target}{suffix}")
        notices = package.notices(files)
        for name, body in files.items():
            if name.startswith("FlyBrainTrauma/"):
                name = name.removeprefix("FlyBrainTrauma/")
            elif name not in notices:
                continue

            if name in {"PluginInfo.xml", "filelist.xml"}:
                body = body.replace(b"\r\n", b"\n")

            if name == "Mac/Server/FlyBrainTrauma.deps.json" and name in content:
                content[name] = merge_mac_dependencies(content[name], body, version)
            else:
                require(content.setdefault(name, body) == body, f"Conflicting Workshop file {name} for {target}")

    folders = {install.TARGETS[target][1] for target in platforms}
    info = ElementTree.fromstring(content["PluginInfo.xml"])
    for entry in info.findall("MainAssemblyInfo"):
        if entry.get("platforms") not in folders:
            info.remove(entry)

    ElementTree.indent(info)
    content["PluginInfo.xml"] = ElementTree.tostring(info, encoding="utf-8", xml_declaration=True)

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
    parser.add_argument("--skip-tests", action="store_true")
    args = parser.parse_args()
    stage(args.input, args.out, args.version, args.revision, args.targets, args.digest, skip_tests=args.skip_tests)


if __name__ == "__main__":
    main()
