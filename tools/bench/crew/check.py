import argparse
import csv
import json
from collections import Counter, defaultdict
from pathlib import Path


def samples(path, key):
    grouped = defaultdict(list)
    with path.open() as stream:
        for sample in csv.DictReader(stream):
            grouped[sample[key]].append(sample)

    return grouped


def direction(row, x, y):
    return tuple(1 if n > 0.1 else -1 if n < -0.1 else 0 for n in (float(row[x]), float(row[y])))


def check_reactor(actors, items, ticks):
    (actor, crew), = actors.items()
    (reactor, readings), = items.items()
    mode = readings[0]["mode"]
    if crew[0]["role"] != "mechanic" or any([int(r["tick"]) for r in rows] != list(range(1, ticks + 1)) for rows in (crew, readings)):
        raise ValueError("Expected a single mechanic and continuous reactor readings")

    target = f"Shutdown:{reactor}"
    offered = [r["tick"] for r in crew if target in (r["left"], r["right"])]
    chosen = [r["tick"] for r in crew if r["goal"] == target]
    hot = [r for r in readings if r["critical"] == "True" and r["power"] == "True"]
    off = next((r for r in readings if r["power"] == "False"), None)
    print(mode, actor, "seed", crew[0]["seed"], "reactor", reactor, "hot ticks", len(hot), "offered", len(offered),
          "chosen", len(chosen), "power off tick", off and off["tick"], "operator", off and off["operator"])
    if not any(r["visible"] == r["reach"] == "True" for r in hot):
        raise ValueError("No critical powered reactor in sight and reach")

    if any((r["manual"] == "True") != (mode == "reactor-manual") or
           (r["signal"] == "True") != (mode == "reactor-signal") for r in hot):
        raise ValueError("Unexpected reactor control state")

    if mode == "reactor":
        if not chosen or not off or int(chosen[0]) > int(off["tick"]) or off["operator"] != actor:
            raise ValueError("No emergency shutdown by the mechanic")
    elif offered or chosen or off:
        raise ValueError("Shutdown during manual or signal control")


def check_patrol(actors, items, ordered):
    if {rows[0]["prefab"] for rows in items.values()} != {"smallpump", "supercapacitor"}:
        raise ValueError("Missing patrol equipment")

    for actor, rows in actors.items():
        rooms = {r["hull"] for r in rows if r["hull"]}
        print(actor, "rooms entered", len(rooms))
        if len(rooms) < 5:
            raise ValueError(f"{actor} only visited {len(rooms)} rooms")

        if ordered and rows[0]["role"] == "engineer" and not any(
            r["objective"] == "repairsystems" and r["goal"].startswith("Inspect:") for r in rows
        ):
            raise ValueError("The engineer never searched under the repair order")

        for item, readings in items.items():
            if readings[0]["visible"] or readings[0]["reach"]:
                raise ValueError(f"{item} was not hidden at the start")

            target = f"Repair:{item}"
            seen = next((int(r["tick"]) for r in readings if actor in r["visible"].split()), None)
            offer = next((int(r["tick"]) for r in rows if target in (r["left"], r["right"])), None)
            if offer is not None and (seen is None or offer < seen):
                raise ValueError(f"{actor} sensed {item} before seeing it")

            if any(r["fixer"] == actor for r in readings) and not any(r["goal"] == target for r in rows):
                raise ValueError(f"{actor} repaired {item} without choosing it")


def check(folder, require_repairs):
    run = json.loads((folder / "run.json").read_text())
    log = (folder / "server.log").read_text()
    ticks = run["ticks"]
    if run["exit"] or run["forced"] or run.get("observed_seed") != run["seed"] or f"FBT measurement sealed {ticks} crew ticks complete" not in log:
        raise ValueError(f"Unfinished run in {folder}")

    actors = samples(folder / "frames.csv", "actor")
    items = samples(folder / "frames.items.csv", "item")
    if run["bodies"] == 1 and not require_repairs:
        check_reactor(actors, items, ticks)
        return

    if len(actors) != 2 or len({row["seed"] for rows in actors.values() for row in rows}) != 2:
        raise ValueError(f"Expected two actors with independent seeds in {folder}")

    print(folder.name, run["seed"], ticks, "ticks")
    sequences = []
    grid = {1, ticks, *range(6, ticks + 1, 6)}
    for actor, rows in actors.items():
        series = {int(r["tick"]): r for r in rows if int(r["tick"]) in grid}
        if series.keys() != grid or len({r["seed"] for r in rows}) != 1:
            raise ValueError(f"Missing samples or seed changed for {actor}")

        sequences.append(series)
        goals = Counter(r["goal"] or "-" for r in series.values())
        failures = Counter(r["failed"] for r in rows if r["failed"])
        activity = Counter(r["activity"] or "-" for r in series.values())
        objectives = Counter(r.get("objective", "unrecorded") or "-" for r in series.values())
        act = max(float(r["act"]) for r in rows)
        seen = {r[side] for r in rows for side in ("left", "right") if r[side]}
        tasks = sorted({goal.split(":")[0] for goal in seen})
        print(actor, rows[0]["role"], "seed", rows[0]["seed"], "goal samples", dict(goals), "activity", dict(activity),
              "objective", dict(objectives), "seen", len(seen), tasks, "peak act", act, "failures", dict(failures), "rewards", sum(int(r["reward"]) for r in rows))

    pairs = [(a["goal"], sequences[1][tick]["goal"]) for tick, a in sequences[0].items() if a["goal"] and sequences[1][tick]["goal"]]
    print("same target", sum(a == b for a, b in pairs), "same task", sum(a.split(":")[0] == b.split(":")[0] for a, b in pairs),
          "of", len(pairs), "with both pursuing goals")
    for x, y in (("dx", "dy"), ("vx", "vy")):
        both = same = either = 0
        for tick in grid:
            a, b = (direction(s[tick], x, y) for s in sequences)
            either += any(a) or any(b)
            both += any(a) and any(b)
            same += a == b and any(a)

        print("desired" if x == "dx" else "actual", "same direction", same, "both moving", both, "either moving", either, "of", len(grid))

    completed = 0
    jobtest = "Crew probe tick 0: fbt debug jobtest all" in log
    patrol = run.get("script") in ("patrol", "patrol-order")
    if patrol:
        check_patrol(actors, items, run["script"] == "patrol-order")

    for item, rows in items.items():
        fixers = {r["fixer"] for r in rows if r["fixer"]}
        last_fix = next((r["tick"] for r in reversed(rows) if r["fixer"]), None)
        start, end = float(rows[0]["condition"]), float(rows[-1]["condition"])
        full = next((int(r["tick"]) for r in rows if r.get("full") == "True" or "full" not in r and float(r["condition"]) >= 100), None)
        engaged = any(float(b["condition"]) > float(a["condition"]) and a["fixer"] in actors for a, b in zip(rows, rows[1:]))
        damaged = start == 60 if patrol else start < 100 if jobtest else start <= 25.01
        if damaged and full and engaged and fixers <= actors.keys():
            completed += 1

        print(item, rows[0]["prefab"], "condition", start, "to", end, "full tick", full, "fixers", sorted(fixers), "last fixing tick", last_fix,
              "visible samples", sum(bool(r["visible"]) for r in rows), "in reach", sum(bool(r["reach"]) for r in rows))

    if (require_repairs or patrol) and (len(items) != 2 or completed != 2):
        raise ValueError(f"Expected both damaged devices repaired by the bound crew in {folder}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("folders", type=Path, nargs="+")
    parser.add_argument("--require-repairs", action="store_true")
    options = parser.parse_args()
    for trial in options.folders:
        check(trial, options.require_repairs)
