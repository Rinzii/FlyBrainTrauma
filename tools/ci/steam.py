import argparse
import base64
import http.client
import json
import os
import signal
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from html.parser import HTMLParser
from pathlib import Path
from xml.etree import ElementTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

import workflow
from package_release import bootstrap, install, require


APP = 602960
TITLE = "FlyBrainTrauma"
MAIN_TITLE = "FlyBrainTrauma (main)"
DESCRIPTION = "FlyBrainTrauma gives each crew bot in Barotrauma its own simulated fruit fly brain. The flies are angy."
VISIBILITY = {"unlisted": 3, "listed": 0}
INSTALLERS = {
    "win32": ("steamcmd.zip", "7669b170dee42db8ee2273775ed7dfb2d173bdba1b849f70d2c7b379290bce13"),
    "darwin": ("steamcmd_osx.tar.gz", "8ecc17c8988e5acadcc78e631c48490f76150f2dfaa6cf8d7b4b67b097bd753b"),
    "linux": ("steamcmd_linux.tar.gz", "cebf0046bfd08cf45da6bc094ae47aa39ebf4155e5ede41373b579b8f1071e7c"),
}
NETWORK_ERRORS = (urllib.error.URLError, TimeoutError, ConnectionError, http.client.IncompleteRead)
SESSION_CONFLICT = "Another Steam login interrupted the download"


def steamcmd(directory):
    archive, sha256 = INSTALLERS[sys.platform]
    url = f"https://steamcdn-a.akamaihd.net/client/installer/{archive}"
    for attempt in range(3):
        try:
            path = bootstrap.download(archive, url, sha256)
            break
        except NETWORK_ERRORS as error:
            if isinstance(error, urllib.error.HTTPError) and error.code not in (408, 429, 500, 502, 503, 504):
                raise

            if attempt == 2:
                raise

            print("SteamCMD installer download interrupted. Retrying.", flush=True)
            time.sleep(5 * (attempt + 1))

    if sys.platform == "win32":
        with zipfile.ZipFile(path) as packed:
            packed.extract("steamcmd.exe", directory)

        return directory / "steamcmd.exe"

    with tarfile.open(path) as packed:
        packed.extractall(directory, filter="data")

    return directory / "steamcmd.sh"


def execute(args, env, timeout):
    with subprocess.Popen(args, cwd=args[0].parent, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=os.name == "posix") as process:
        try:
            output, _ = process.communicate(timeout=timeout)
        except subprocess.TimeoutExpired:
            if os.name == "posix":
                try:
                    os.killpg(process.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            else:
                process.kill()

            raise

        return subprocess.CompletedProcess(args, process.returncode, stdout=output)


def initialize(directory, env):
    for attempt in range(2):
        root = directory / f"steamcmd-{attempt}"
        root.mkdir()
        executable = steamcmd(root)

        if sys.platform != "win32":
            env["HOME"] = str(root)

        if sys.platform == "darwin":
            root = root / "Library/Application Support/Steam"
        elif sys.platform == "linux":
            root = root / "Steam"

        setup = [executable, "+quit"]
        try:
            process = execute(setup, env, timeout=180)
            if process.returncode == 42 or (sys.platform == "win32" and process.returncode == 7):
                print(f"SteamCMD setup exited with {process.returncode}. Restarting in place.", flush=True)
                process = execute(setup, env, timeout=180)

            if process.returncode == 0 and b"fatal error" not in process.stdout.lower():
                return executable, root

            reason = f"exit {process.returncode}"
        except subprocess.TimeoutExpired:
            reason = "timed out"

        if not attempt:
            print(f"SteamCMD setup failed ({reason}). Retrying in a fresh directory.", flush=True)

    raise ValueError(f"SteamCMD setup failed ({reason})")


def failure(output, content_log, offset, exit_code):
    output = b"\n".join(line for line in output.splitlines() if b'" = "' not in line)
    if any(error in output for error in (b"invalid password", b"password:", b"steam guard", b"steamguard",
                                         b"expired login", b"invalid login", b"two-factor", b"account logon denied")):
        return "Steam login rejected. Check STEAM_USERNAME and refresh STEAM_CONFIG_VDF", 0

    if b"rate limit" in output or b"too many login" in output:
        return "Steam rate limited the login. Wait before starting another run", 0

    if b"access denied" in output:
        return "Steam denied access to the requested operation", 0

    if b"command not found:" in output:
        return "SteamCMD did not recognize a command", 0

    if content_log and content_log.is_file():
        app = f"AppID {APP} ".encode()
        with content_log.open("rb") as stream:
            stream.seek(offset)
            lines = stream.read().splitlines()

        for line in reversed(lines):
            if app in line and (b"update canceled" in line or b"scheduler finished" in line):
                output += b"\n" + line.lower()
                break

    if b"no subscription" in output or b"missing license" in output:
        return "The Steam account needs a Barotrauma license", 0

    if b"invalid platform" in output:
        return "Steam has no matching Barotrauma depot for this runner", 0

    if b"disk write" in output or b"disk space" in output or b"file privileges" in output:
        return "Steam could not write to the installation drive", 0

    if any(error in output for error in (b"logged in elsewhere", b"session replaced", b"logonsessionreplaced",
                                         b"loggedinelsewhere", b"logged in from another")):
        return SESSION_CONFLICT, 30

    if b"missing configuration" in output or b"missing app info" in output:
        return "Steam did not load the Barotrauma depot configuration", 5

    if any(error in output for error in (b"timeout", b"timed out", b"no connection", b"service unavailable",
                                         b"content servers unreachable", b"missing download files", b"corrupt update files",
                                         b"network unreachable", b"connection reset", b"servers are too busy")):
        return "Steam connection or download interrupted", 5

    if b"login failed" in output or b"logon failure" in output or b"login failure" in output:
        return "Steam login failed. Check STEAM_USERNAME and STEAM_CONFIG_VDF", 0

    state, suffix, _ = output.partition(b"state is 0x")[2].partition(b" after update job")
    if suffix and 1 <= len(state) <= 8 and all(digit in b"0123456789abcdef" for digit in state):
        return f"Barotrauma update stopped in state 0x{state.decode()}", 5 if state in (b"202", b"602") else 0

    if b"logging in" in output and b"waiting for user info...ok" not in output:
        return "Steam login did not complete", 0

    if exit_code == 5 and content_log:
        if b"update state (" in output:
            return "SteamCMD stopped after starting the game update", 15

        if b"waiting for user info...ok" in output:
            return "SteamCMD stopped after login before reporting download progress", 15

        return "SteamCMD stopped without confirming login", 15

    return "SteamCMD did not complete the command", 0


def run(directory, command, path, *, parallel=False):
    username = os.environ.get("STEAM_USERNAME", "")
    encoded = os.environ.get("STEAM_CONFIG_VDF", "")
    require(username.isascii() and username.replace("_", "").isalnum() and encoded,
            "Set STEAM_USERNAME and STEAM_CONFIG_VDF")
    config = base64.b64decode("".join(encoded.split()), validate=True)
    require(config, "Empty SteamCMD config")

    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("STEAM_", "GITHUB_", "GH_", "ACTIONS_"))}
    executable, root = initialize(directory, env)
    settings = root / "config"
    settings.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=settings, delete=False) as stream:
        stream.write(config)

    Path(stream.name).replace(settings / "config.vdf")

    options = ["+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1"]
    content_log = None
    commands = ["+login", username]
    if command == "app_update":
        options.extend(["+@sSteamCmdForcePlatformBitness", "64"])
        options.extend(["+csecManifestDownloadTimeout", "300", "+DepotDownloadProgressTimeout", "300"])
        options.extend(["+force_install_dir", path])
        commands.extend(["+app_info_update", "1", "+app_info_print", str(APP), "+app_update", str(APP), "validate"])
        content_log = root / "logs/content_log.txt"
    elif command == "workshop_download_item":
        options.extend(["+force_install_dir", directory])
        commands.extend(["+workshop_download_item", str(APP), path])
    else:
        commands.extend(["+" + command, path])

    args = [executable, *options, *commands, "+quit"]
    for attempt in range(3):
        offset = content_log.stat().st_size if content_log and content_log.is_file() else 0
        try:
            process = execute(args, env, timeout=900)
        except subprocess.TimeoutExpired:
            status = "timed out"
            reason, delay = "SteamCMD exceeded 15 minutes", 5
        else:
            output = process.stdout.lower()
            errors = (b"error!", b"error (", b"failed (", b"fatal error", b"command not found:", b"login failure:")
            if process.returncode == 0 and not any(error in output for error in errors):
                return True

            status = f"exit {process.returncode}"
            reason, delay = failure(output, content_log, offset, process.returncode)
            if parallel and command == "app_update" and delay and (reason == SESSION_CONFLICT or process.returncode == 5):
                print(f"{reason} ({status}). Waiting for the other downloads before resuming.", flush=True)
                return False

        if command != "app_update" or not delay or attempt == 2:
            message = f"SteamCMD {command} failed ({status}). {reason}"
            if command == "workshop_build_item":
                message += ". Check your Workshop items before retrying."

            raise ValueError(message)

        delay *= attempt + 1
        print(f"{reason} ({status}). Retrying the Barotrauma download in {delay}s.", flush=True)
        time.sleep(delay)


def download_game(parallel, resume):
    game = Path(os.environ["RUNNER_TEMP"]) / "Barotrauma"
    game.mkdir(exist_ok=resume)
    with tempfile.TemporaryDirectory() as scratch:
        if not run(Path(scratch), "app_update", game, parallel=parallel):
            workflow.output(deferred="true")
            return

    if sys.platform == "darwin":
        game = game / "Barotrauma.app/Contents/MacOS"

    require(all((game / name).is_file() for name in ("Barotrauma.dll", "DedicatedServer.dll")),
            "Barotrauma client or server missing. Check that the Steam account owns the game for this platform.")
    workflow.output(game=game)


def listing(version):
    visibility = os.environ["VISIBILITY"]
    create = os.environ["CREATE"]
    require(visibility in VISIBILITY and create in {"true", "false"}, "Invalid Workshop options")
    main = "-main." in version
    require(not main or visibility == "unlisted", "Main builds must be unlisted")

    title = MAIN_TITLE if main else TITLE
    numeric = install.mod_version(version)
    fields = {"visibility": str(VISIBILITY[visibility]), "changenote": f"{title} {version if main else numeric}"}
    if main or create == "true":
        fields["title"] = title

    if create == "true":
        fields["description"] = DESCRIPTION

    return fields


def preview(fields):
    action = "Create" if "description" in fields else "Update"
    title = fields.get("title", TITLE)
    print(f"### {action} {title} on the Barotrauma Steam Workshop ({os.environ['VISIBILITY']})\n")
    if "description" in fields:
        print(f"**{fields['title']}**\n\n{fields['description']}\n")
    elif "title" in fields:
        print(f"**{title}**\n\nKeep the current description.\n")
    else:
        print("Keep the current title and description.\n")

    print(f"**Change note**  \n{fields['changenote']}\n")
    print("Upload the combined mod, licenses, notices and matching source from workshop-review.")


def details(item):
    url = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"
    form = urllib.parse.urlencode({"itemcount": 1, "publishedfileids[0]": item})
    with urllib.request.urlopen(url, form.encode(), timeout=15) as response:
        try:
            entry = json.load(response)["response"]["publishedfiledetails"][0]
        except (ValueError, KeyError, IndexError, TypeError):
            return {}

    return entry if isinstance(entry, dict) else {}


def matches(entry, item, title):
    return (entry.get("result") == 1 and entry.get("publishedfileid") == item
            and entry.get("consumer_app_id") == APP and entry.get("title") == title
            and type(entry.get("time_updated")) is int and entry["time_updated"] > 0)


class WorkshopChange(HTMLParser):
    def __init__(self, item):
        super().__init__()
        self.link = f"https://steamcommunity.com/sharedfiles/filedetails/?id={item}"
        self.linked = False
        self.game = False
        self.title = ""
        self.note = ""
        self.updated = 0
        self.changes = 0
        self.field = None

    def handle_starttag(self, tag, attrs):
        attributes = dict(attrs)
        classes = (attributes.get("class") or "").split()
        if tag == "div" and "changeLogCtn" in classes:
            self.changes += 1

        if self.changes == 0:
            if tag == "a" and attributes.get("data-appid") == str(APP):
                self.game = True
            elif tag == "a" and attributes.get("href") == self.link and "description" in classes:
                self.linked = True
            elif tag == "div" and "workshopItemTitle" in classes:
                self.field = "title"
        elif self.changes == 1 and tag == "p" and not self.updated:
            stamp = attributes.get("id") or ""
            if 0 < len(stamp) <= 12 and stamp.isascii() and stamp.isdecimal():
                self.updated = int(stamp)
                self.field = "note"

    def handle_data(self, text):
        if self.field == "title":
            self.title += text
        elif self.field == "note":
            self.note += text

    def handle_endtag(self, tag):
        if (self.field == "title" and tag == "div") or (self.field == "note" and tag == "p"):
            self.field = None


def latest_change(item, title):
    url = f"https://steamcommunity.com/sharedfiles/filedetails/changelog/{item}?l=english"
    change = WorkshopChange(item)
    request = urllib.request.Request(url, headers={"User-Agent": "FlyBrainTrauma Workshop publisher"})
    with urllib.request.urlopen(request, timeout=15) as response:
        change.feed(response.read().decode("utf-8", errors="replace"))
        change.close()

    if change.game and change.linked and change.title.strip() == title and change.note.strip():
        return change.updated, change.note.strip()

    return 0, ""


def installed_update(workshop, item, title, content=None):
    metadata = install.read_vdf(workshop / f"appworkshop_{APP}.acf")["appworkshop"]
    require(metadata["appid"] == str(APP), "Unexpected Workshop game")
    updated = int(metadata["workshopitemsinstalled"][item]["timeupdated"])
    folder = workshop / "content" / str(APP) / item
    manifest = ElementTree.parse(folder / "filelist.xml").getroot()
    sources = list(folder.glob("FlyBrainTrauma-v*-source.tar.gz"))
    require(len(sources) == 1 and sources[0].is_file(), "Missing or ambiguous Workshop source archive")
    version = sources[0].name.removeprefix("FlyBrainTrauma-v").removesuffix("-source.tar.gz")
    workflow.version_number(version)
    require(updated > 0 and manifest.tag == "contentpackage" and manifest.get("name") == TITLE
            and manifest.get("modversion") == install.mod_version(version) and ("-main." in version) == (title == MAIN_TITLE),
            f"Expected the existing {title} item for Barotrauma")

    if content is not None:
        require(install.hashes(folder) == install.hashes(content), "Workshop download differs from the staged files")

    return updated


def download_update(item, title, content=None):
    print("Checking the Workshop item through SteamCMD.", flush=True)
    with tempfile.TemporaryDirectory() as scratch:
        directory = Path(scratch)
        run(directory, "workshop_download_item", item)
        manifests = list(directory.rglob(f"steamapps/workshop/appworkshop_{APP}.acf"))
        require(len(manifests) == 1, "SteamCMD did not return a unique Workshop manifest")
        try:
            return installed_update(manifests[0].parent, item, title, content)
        except (OSError, KeyError, TypeError, ValueError, ElementTree.ParseError, install.InstallError):
            raise ValueError(f"Could not verify the downloaded {title} item for Barotrauma") from None


def lookup(item, title, allow_notes):
    try:
        entry = details(item)
    except urllib.error.HTTPError as error:
        if error.code != 429 or not allow_notes:
            raise

        print("Steam rate limited the item API (HTTP 429). Checking change notes.", flush=True)
    else:
        if not allow_notes or entry != {"publishedfileid": item, "result": 9}:
            return entry, 0, ""

    updated, note = latest_change(item, title)
    return {}, updated, note


def verify(item, visibility, previous, title, changenote, content=None):
    unlisted = visibility == VISIBILITY["unlisted"]
    for delay in (0, 2, 4, 8, 16, 30):
        time.sleep(delay)
        try:
            entry, updated, note = lookup(item, title, unlisted)
        except urllib.error.HTTPError as error:
            if error.code == 429 and unlisted and content is not None:
                print("Steam rate limited change notes (HTTP 429).", flush=True)
                time.sleep(5)
                try:
                    if download_update(item, title, content) > previous:
                        return False
                except ValueError:
                    print("SteamCMD could not confirm the uploaded files.", flush=True)

                break

            continue
        except NETWORK_ERRORS:
            continue

        if updated > previous and note == changenote:
            return False

        if (matches(entry, item, title) and entry.get("visibility") == visibility
                and entry.get("time_updated", 0) > previous):
            return True

    raise ValueError("Steam accepted the upload but its visibility or update could not be confirmed. "
                     "Check your Workshop items before retrying. Do not create another item.")


def valid_id(item):
    return (0 < len(item) <= 20 and item.isascii() and item.isdecimal()
            and not item.startswith("0") and int(item) < 2**64)


def destination(fields):
    title = fields.get("title", TITLE)
    id_key = "STEAM_MAIN_WORKSHOP_ID" if title == MAIN_TITLE else "STEAM_WORKSHOP_ID"
    item = os.environ.get(id_key, "")
    if os.environ["CREATE"] == "true":
        require(not item and os.environ["GITHUB_RUN_ATTEMPT"] == "1",
                f"Create requires a new run and no {id_key}. Check your Workshop items first.")
        return "0", 0, id_key

    require(valid_id(item), f"Set {id_key} to the existing item ID or choose Create for the first upload")
    require(os.environ.get("STEAM_MAIN_WORKSHOP_ID") != os.environ.get("STEAM_WORKSHOP_ID"),
            "Use separate Workshop items for main and tagged releases")

    for delay in (0, 2, 4):
        time.sleep(delay)
        try:
            entry, updated, _ = lookup(item, title, True)
        except urllib.error.HTTPError as error:
            if error.code == 429:
                print("Steam rate limited change notes (HTTP 429).", flush=True)
                return item, download_update(item, title), id_key

            continue
        except NETWORK_ERRORS:
            continue

        if updated:
            return item, updated, id_key

        if entry:
            break
    else:
        raise ValueError("Steam did not return Workshop item details. Publication stopped.")

    require(matches(entry, item, title), f"Expected the existing {title} item for Barotrauma")
    return item, entry["time_updated"], id_key


def publish(content, version):
    fields = listing(version)
    root = ElementTree.parse(content / "filelist.xml").getroot()
    require(root.get("name") == TITLE and root.get("modversion") == install.mod_version(version),
            "Workshop content version mismatch")

    item, previous, id_key = destination(fields)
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

    if item == "0":
        print(f"Steam created the item. Save its ID from your Workshop files as {id_key} and leave Create unchecked.",
              flush=True)

    visibility_confirmed = verify(published, int(fields["visibility"]), previous, fields.get("title", TITLE),
                                  fields["changenote"], content)
    if visibility_confirmed:
        print(f"Verified {fields['changenote']} on the Barotrauma Workshop ({os.environ['VISIBILITY']}).")
    else:
        print(f"Verified {fields['changenote']} on the Barotrauma Workshop.")
        print("::warning::Unlisted visibility was requested. Steam omitted visibility from its API response. "
              "Check the visibility in your Workshop files.")


def main():
    parser = argparse.ArgumentParser(allow_abbrev=False)
    commands = parser.add_subparsers(dest="command", required=True)
    download = commands.add_parser("install").add_mutually_exclusive_group()
    download.add_argument("--parallel", action="store_true")
    download.add_argument("--resume", action="store_true")

    commands.add_parser("preview").add_argument("--version", required=True)
    commands.add_parser("check").add_argument("--version", required=True)
    upload = commands.add_parser("publish")
    upload.add_argument("--version", required=True)
    upload.add_argument("--content", type=Path, required=True)

    args = parser.parse_args()
    if args.command == "install":
        download_game(args.parallel, args.resume)
    elif args.command == "preview":
        preview(listing(args.version))
    elif args.command == "check":
        destination(listing(args.version))
    else:
        publish(args.content, args.version)


if __name__ == "__main__":
    main()
