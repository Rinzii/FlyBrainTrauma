"""E11 quick form: find a descending neuron pair whose left minus right rate follows the side of a looming stimulus."""

from __future__ import annotations

import argparse
import subprocess
import sys
from pathlib import Path

CANDIDATES = ("DNp01", "DNp02", "DNp04", "DNp11")
SELECTION_SEEDS = range(1, 11)
HOLDOUT_SEEDS = range(11, 21)
CELLS = ("L", "R")
RATE_HZ = 150
DURATION_MS = 600


def mean_rates(scenario: Path, graph: Path, seed: int, side: str) -> dict[str, float]:
    reports = [f"{candidate}/{cell}" for candidate in CANDIDATES for cell in CELLS]
    command = [
        str(scenario),
        "--graph", str(graph),
        "--seed", str(seed),
        "--ms", str(DURATION_MS),
        "--stim", f"LC4/{side}:{RATE_HZ};LPLC2/{side}:{RATE_HZ}",
        "--report", ";".join(reports),
    ]
    output = subprocess.run(command, capture_output=True, text=True, check=True).stdout
    sums = [0.0] * len(reports)
    ticks = 0
    for line in output.splitlines():
        fields = line.split()
        # Data rows are t_ms then active then spikes then one rate per report.
        if len(fields) == 3 + len(reports) and fields[0].isdigit():
            ticks += 1
            for k in range(len(reports)):
                sums[k] += float(fields[3 + k])

    if ticks != DURATION_MS // 50:
        raise RuntimeError(f"seed {seed} side {side}: expected {DURATION_MS // 50} ticks, read {ticks}")

    return {report: total / ticks for report, total in zip(reports, sums)}


def separates(d_right: float, d_left: float) -> bool:
    return d_right != 0 and d_left != 0 and (d_right > 0) != (d_left > 0)


def main() -> int:
    root = Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--scenario", type=Path, default=root / "build/tools/fbt_scenario")
    parser.add_argument("--graph", type=Path, default=root / "cache/malecns-v1.0.fbg")
    args = parser.parse_args()

    differences: dict[int, dict[str, tuple[float, float]]] = {}
    for seed in [*SELECTION_SEEDS, *HOLDOUT_SEEDS]:
        right = mean_rates(args.scenario, args.graph, seed, "R")
        left = mean_rates(args.scenario, args.graph, seed, "L")
        differences[seed] = {c: (right[f"{c}/L"] - right[f"{c}/R"], left[f"{c}/L"] - left[f"{c}/R"]) for c in CANDIDATES}

    print("seed  " + "  ".join(f"{c:>21}" for c in CANDIDATES))
    print("      " + "  ".join(f"{'d_right':>10} {'d_left':>10}" for _ in CANDIDATES))
    for seed, row in differences.items():
        cells = []
        for candidate in CANDIDATES:
            d_right, d_left = row[candidate]
            mark = "+" if separates(d_right, d_left) else " "
            cells.append(f"{d_right:>10.1f} {d_left:>9.1f}{mark}")

        print(f"{seed:>4}  " + "  ".join(cells))

    def score(candidate: str) -> tuple[int, float]:
        rows = [differences[seed][candidate] for seed in SELECTION_SEEDS]
        count = sum(1 for d_right, d_left in rows if separates(d_right, d_left))
        spread = sum(abs(d_right - d_left) for d_right, d_left in rows) / len(rows)

        return count, spread

    for candidate in CANDIDATES:
        count, spread = score(candidate)
        print(f"selection {candidate}: separates on {count} of {len(SELECTION_SEEDS)}, mean |d_right - d_left| {spread:.1f} Hz")

    chosen = max(CANDIDATES, key=score)
    holdout = sum(1 for seed in HOLDOUT_SEEDS if separates(*differences[seed][chosen]))
    mean_d_right = sum(differences[seed][chosen][0] for seed in SELECTION_SEEDS) / len(SELECTION_SEEDS)
    
    # A right stimulus that drives the right cell harder is ipsilateral.
    mapping = "ipsilateral" if mean_d_right < 0 else "contralateral"
    verdict = "PASS" if holdout >= 8 else "FAIL"
    print(f"chosen {chosen} ({mapping}): separates on {holdout} of {len(HOLDOUT_SEEDS)} fresh seeds: {verdict}")

    return 0 if verdict == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main())
