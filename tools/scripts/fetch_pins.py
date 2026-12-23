"""Fetch the pinned sources into a cache folder outside version control and check each commit."""

from __future__ import annotations

import argparse
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path


@dataclass(frozen=True)
class Pin:
    name: str
    url: str
    commit: str
    sparse: tuple[str, ...] | None


PINS = (
    Pin(
        name="game",
        url="https://github.com/FakeFishGames/Barotrauma.git",
        commit="0ff1b79907df375b6edfc053d06435dc9f06eb4d",
        sparse=(
            "/Barotrauma/BarotraumaShared/SharedSource/",
            "/Barotrauma/BarotraumaServer/ServerSource/",
            "/Barotrauma/BarotraumaServer/*.csproj",
            "/LICENSE*",
            "/EULA*",
        ),
    ),
)


class PinError(Exception):
    pass


def git(cwd: Path, *args: str) -> str:
    result = subprocess.run(["git", *args], cwd=cwd, capture_output=True, text=True)
    if result.returncode != 0:
        raise PinError(f"git {' '.join(args)} failed in {cwd} with {result.returncode}: {result.stderr.strip()}")

    return result.stdout.strip()


def fetch_pin(cache_root: Path, pin: Pin) -> None:
    target = cache_root / f"{pin.name}-{pin.commit[:12]}"
    if (target / ".git").exists():
        head = git(target, "rev-parse", "HEAD")
        if head != pin.commit:
            raise PinError(f"{target} is at {head}, expected {pin.commit}")

        print(f"{pin.name}: present at {head}")

        return

    if target.exists() and any(target.iterdir()):
        raise PinError(f"{target} exists and is not an empty checkout. Remove it by hand first.")

    target.mkdir(parents=True, exist_ok=True)
    git(target, "init", "-q")
    git(target, "remote", "add", "origin", pin.url)
    fetch_args = ["fetch", "-q", "--depth", "1"]
    if pin.sparse is not None:
        git(target, "sparse-checkout", "set", "--no-cone", *pin.sparse)
        fetch_args.append("--filter=blob:none")

    fetch_args += ["origin", pin.commit]
    git(target, *fetch_args)
    git(target, "checkout", "-q", "--detach", pin.commit)
    head = git(target, "rev-parse", "HEAD")
    if head != pin.commit:
        raise PinError(f"{pin.name}: checked out {head}, expected {pin.commit}")

    status = git(target, "status", "--porcelain")
    if status:
        raise PinError(f"{pin.name}: working tree differs from the commit:\n{status}")

    print(f"{pin.name}: fetched {head} into {target}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, default=Path(__file__).resolve().parents[2] / "cache", help="cache folder (default: cache/ at the repository root)")
    parser.add_argument("pins", nargs="*", metavar="pin", help="game (default)")
    args = parser.parse_args()
    known = [pin.name for pin in PINS]
    unknown = [name for name in args.pins if name not in known]
    if unknown:
        parser.error(f"unknown pin {', '.join(unknown)}. Known: {', '.join(known)}")

    cache_root = args.cache.resolve()
    cache_root.mkdir(parents=True, exist_ok=True)
    try:
        for pin in PINS:
            if not args.pins or pin.name in args.pins:
                fetch_pin(cache_root, pin)
    except PinError as error:
        print(error, file=sys.stderr)
        return 1

    return 0


if __name__ == "__main__":
    sys.exit(main())
