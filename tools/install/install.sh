#!/bin/sh
set -eu
dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
if ! command -v python3 >/dev/null 2>&1; then
    echo "FlyBrainTrauma requires Python 3.11 or newer." >&2
    exit 2
fi
exec python3 -IB "$dir/install.py" "$@"
