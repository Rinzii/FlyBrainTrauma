import argparse
import base64
import json
import os
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import workflow
from package_release import bootstrap, install, require


APP = 602960
TITLE = "FlyBrainTrauma"
DESCRIPTION = "FlyBrainTrauma gives each crew bot in Barotrauma its own simulated fruit fly brain. The flies are angy."
VISIBILITY = {"unlisted": 3, "listed": 0}
INSTALLERS = {
    "win32": ("steamcmd.zip", "7669b170dee42db8ee2273775ed7dfb2d173bdba1b849f70d2c7b379290bce13"),
    "darwin": ("steamcmd_osx.tar.gz", "8ecc17c8988e5acadcc78e631c48490f76150f2dfaa6cf8d7b4b67b097bd753b"),
    "linux": ("steamcmd_linux.tar.gz", "cebf0046bfd08cf45da6bc094ae47aa39ebf4155e5ede41373b579b8f1071e7c"),
}


def steamcmd(directory):
    archive, sha256 = INSTALLERS[sys.platform]
    path = bootstrap.download(archive, f"https://steamcdn-a.akamaihd.net/client/installer/{archive}", sha256)
    if sys.platform == "win32":
        with zipfile.ZipFile(path) as packed:
            packed.extract("steamcmd.exe", directory)

        return directory / "steamcmd.exe"

    with tarfile.open(path) as packed:
        packed.extractall(directory, filter="data")

    return directory / "steamcmd.sh"


def run(directory, command, path):
    username = os.environ.get("STEAM_USERNAME", "")
    encoded = os.environ.get("STEAM_CONFIG_VDF", "")
    require(username.isascii() and username.replace("_", "").isalnum() and encoded,
            "Set STEAM_USERNAME and STEAM_CONFIG_VDF")
    config = base64.b64decode("".join(encoded.split()), validate=True)
    require(config, "Empty SteamCMD config")

    executable = steamcmd(directory)
    settings = directory / "config"
    settings.mkdir(exist_ok=True)
    with (settings / "config.vdf").open("xb") as stream:
        stream.write(config)

    options = ["+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1"]
    if command == "app_update":
        options.extend(["+force_install_dir", path])
        arguments = (str(APP), "validate")
    else:
        arguments = (path,)

    env = {key: value for key, value in os.environ.items() if not key.startswith("STEAM_")}
    process = subprocess.run([executable, *options, "+login", username, "+" + command, *arguments, "+quit"],
                             cwd=directory, env=env, stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    require(process.returncode == 0 and b"ERROR!" not in process.stdout,
            f"SteamCMD {command} failed. Check the SteamCMD login, game license and Workshop agreement.")


def download_game():
    game = Path(os.environ["RUNNER_TEMP"]) / "Barotrauma"
    game.mkdir()
    with tempfile.TemporaryDirectory() as scratch:
        run(Path(scratch), "app_update", game)

    if sys.platform == "darwin":
        game = game / "Barotrauma.app/Contents/MacOS"

    require(all((game / name).is_file() for name in ("Barotrauma.dll", "DedicatedServer.dll")),
            "Barotrauma client or server missing")
    workflow.output(game=game)


def listing(version):
    visibility = os.environ["VISIBILITY"]
    create = os.environ["CREATE"]
    require(visibility in VISIBILITY and create in {"true", "false"}, "Invalid Workshop options")
    fields = {"visibility": str(VISIBILITY[visibility]), "changenote": f"{TITLE} {install.mod_version(version)}"}
    if create == "true":
        fields.update(title=TITLE, description=DESCRIPTION)

    return fields


def preview(fields):
    action = "Create" if "title" in fields else "Update"
    print(f"### {action} {TITLE} on the Barotrauma Steam Workshop ({os.environ['VISIBILITY']})\n")
    if "title" in fields:
        print(f"**{fields['title']}**\n\n{fields['description']}\n")
    else:
        print("Keep the current title and description.\n")

    print(f"**Change note**  \n{fields['changenote']}\n")
    print("Upload the combined mod, licenses, notices and matching source from workshop-review.")


def details(item):
    url = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"
    form = urllib.parse.urlencode({"itemcount": 1, "publishedfileids[0]": item})
    with urllib.request.urlopen(url, form.encode(), timeout=15) as response:
        return json.load(response)["response"]["publishedfiledetails"][0]


def matches(entry, item):
    return (entry.get("result") == 1 and entry.get("publishedfileid") == item
            and entry.get("consumer_app_id") == APP and entry.get("title") == TITLE)


def verify(item, visibility, previous):
    for delay in (0, 2, 4, 8, 16, 30):
        time.sleep(delay)
        try:
            entry = details(item)
        except (urllib.error.URLError, TimeoutError):
            continue

        if (matches(entry, item) and entry.get("visibility") == visibility
                and entry.get("time_updated", 0) > previous):
            return

    raise ValueError("Steam accepted the upload but its visibility or update could not be confirmed. "
                     "Check your Workshop items before retrying.")


def valid_id(item):
    return (0 < len(item) <= 20 and item.isascii() and item.isdecimal()
            and not item.startswith("0") and int(item) < 2**64)


def publish(content, fields):
    item = os.environ.get("STEAM_WORKSHOP_ID", "")
    previous = 0
    if "title" in fields:
        require(not item and os.environ["GITHUB_RUN_ATTEMPT"] == "1",
                "Create requires a new run and no STEAM_WORKSHOP_ID. Check your Workshop items first.")
        item = "0"
    else:
        require(valid_id(item), "Set STEAM_WORKSHOP_ID to the existing item ID or choose Create for the first upload")
        entry = details(item)
        require(matches(entry, item), "Expected the existing FlyBrainTrauma item for Barotrauma")
        previous = entry["time_updated"]

    root = ElementTree.parse(content / "filelist.xml").getroot()
    require(root.get("name") == TITLE and fields["changenote"] == f"{TITLE} {root.get('modversion')}",
            "Workshop content version mismatch")

    settings = {"appid": str(APP), "publishedfileid": item, "contentfolder": content.resolve().as_posix(), **fields}
    with tempfile.TemporaryDirectory() as scratch:
        directory = Path(scratch)
        manifest = directory / "workshop.vdf"
        with manifest.open("x", encoding="utf-8") as stream:
            print('"workshopitem"\n{', file=stream)

            for key, value in settings.items():
                require(not any(char in value for char in '"\r\n'), "Invalid Workshop field")
                print(f'    "{key}" "{value}"', file=stream)

            print("}", file=stream)

        run(directory, "workshop_build_item", manifest)
        published = install.read_vdf(manifest)["workshopitem"]["publishedfileid"]
        require(valid_id(published) and item in {"0", published}, "Check the uploaded item ID in Steam before retrying")

    verify(published, int(fields["visibility"]), previous)
    print(f"Verified {fields['changenote']} on the Barotrauma Workshop ({os.environ['VISIBILITY']}).")

    if item == "0":
        print("Save the ID from your Steam Workshop files as STEAM_WORKSHOP_ID before the next run.")


def main():
    parser = argparse.ArgumentParser(allow_abbrev=False)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("install")
    commands.add_parser("preview").add_argument("--version", required=True)
    upload = commands.add_parser("publish")
    upload.add_argument("--version", required=True)
    upload.add_argument("--content", type=Path, required=True)

    args = parser.parse_args()
    if args.command == "install":
        download_game()
    elif args.command == "preview":
        preview(listing(args.version))
    else:
        publish(args.content, listing(args.version))


if __name__ == "__main__":
    main()
