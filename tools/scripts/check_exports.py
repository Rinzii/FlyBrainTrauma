"""Check that the engine library exports exactly the functions its public header declares."""

from __future__ import annotations

import argparse
import subprocess
import sys
from pathlib import Path


def declared(header: Path) -> set[str]:
    names = set()
    for line in header.read_text().splitlines():
        if not line.startswith("FBT_API "):
            continue

        open_paren = line.index("(")
        name_start = line.rfind(" ", 0, open_paren) + 1
        names.add(line[name_start:open_paren].lstrip("*"))

    return names


def exported(library: Path) -> set[str]:
    if sys.platform == "darwin":
        command = ["nm", "-gU", str(library)]
    else:
        command = ["nm", "-D", "--defined-only", str(library)]

    names = set()
    for line in subprocess.run(command, capture_output=True, text=True, check=True).stdout.splitlines():
        fields = line.split()
        if fields:
            name = fields[-1]
            # Mach-O symbols carry a leading underscore.
            names.add(name[1:] if sys.platform == "darwin" and name.startswith("_") else name)

    return names


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("header", type=Path)
    args = parser.parse_args()

    expected = declared(args.header)
    actual = exported(args.library)
    missing = sorted(expected - actual)
    extra = sorted(actual - expected)
    for name in missing:
        print(f"missing export: {name}")

    for name in extra:
        print(f"unexpected export: {name}")

    print(f"{len(actual)} exported, {len(expected)} declared")

    return 1 if missing or extra or not expected else 0


if __name__ == "__main__":
    sys.exit(main())
