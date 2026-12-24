import argparse
import json
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import release
from package_release import install, require, require_revision
from workflow import command


def check():
    require(os.getenv("GH_TOKEN"), "Set RELEASE_SETTINGS_TOKEN with read-only Administration access")
    settings = command("gh", "api", f"repos/{os.environ['GITHUB_REPOSITORY']}/immutable-releases")
    require(json.loads(settings)["enabled"] is True, "Enable immutable releases before publishing")


def verify_assets(entry, assets, title, notes):
    require(entry["name"] == title and entry["body"].replace("\r\n", "\n") == notes and not entry["prerelease"],
            "GitHub release title, notes or type differ from review")
    missing = set(assets)
    for asset in entry["assets"]:
        name = asset["name"]
        require(name in missing and asset["state"] == "uploaded"
                and (asset["size"], asset["digest"]) == assets[name], f"Unexpected GitHub asset {name}")
        missing.remove(name)
    return sorted(missing)


def publish(folder):
    repo = os.environ["GITHUB_REPOSITORY"]
    version = os.environ["VERSION"]
    revision = os.environ["GITHUB_SHA"]
    require_revision(revision)
    release.version_number(version)
    require(not version.startswith("v") and "-main." not in version, "Only tagged versions can be published")
    release.review(folder, os.environ["DIGEST"])
    tag = "v" + version
    title = f"FlyBrainTrauma {tag}"
    notes = (folder / "RELEASE.md").read_text(encoding="utf-8")
    assets = {path.name: (path.stat().st_size, "sha256:" + install.sha256(path)) for path in folder.iterdir()}
    endpoint = f"repos/{repo}/releases"

    def verify_tag():
        sha = command("gh", "api", f"repos/{repo}/commits/refs/tags/{tag}", "--jq", ".sha")
        require(sha == revision, f"Tag {tag} differs from the reviewed commit")

    verify_tag()
    ids = command("gh", "api", "--paginate", endpoint, "--jq", f'.[] | select(.tag_name == "{tag}") | .id')
    if ids:
        release_id = int(ids)
    else:
        release_id = int(command("gh", "api", endpoint, "-f", f"tag_name={tag}", "-f", f"name={title}",
                                 "-f", f"target_commitish={revision}", "-F", "draft=true",
                                 "-F", f"body=@{folder / 'RELEASE.md'}", "--jq", ".id"))
    path = f"{endpoint}/{release_id}"

    def inspect():
        entry = json.loads(command("gh", "api", path))
        require(entry["tag_name"] == tag, "Release tag changed during publication")
        return entry, verify_assets(entry, assets, title, notes)

    entry, missing = inspect()
    if entry["draft"] and missing:
        command("gh", "release", "upload", tag, "--repo", repo, *(str(folder / name) for name in missing))
        entry, missing = inspect()
    require(not missing, "Incomplete GitHub release assets")
    if entry["draft"]:
        verify_tag()
        command("gh", "api", path, "--method", "PATCH", "-F", "draft=false", "--silent")
        entry, missing = inspect()
    require(not missing and not entry["draft"] and entry["immutable"] is True,
            "GitHub did not confirm a complete immutable release")
    verify_tag()
    print(f"Verified immutable release {tag} at {revision}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(allow_abbrev=False)
    parser.add_argument("operation", choices=["check", "publish"])
    if parser.parse_args().operation == "check":
        check()
    else:
        publish(Path("dist"))
