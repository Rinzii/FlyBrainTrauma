import csv
import json
import sys
from pathlib import Path


def check(folder: Path) -> None:
    trial = json.loads((folder / "run.json").read_text())
    if trial["exit"] != 0 or trial["forced"] or trial.get("errors"):
        raise RuntimeError(f"{folder} server exit {trial['exit']}, forced {trial['forced']}, {trial.get('errors', [])}")

    log = (folder / "server.log").read_text()
    with (folder / "frames.csv").open() as stream:
        rows = list(csv.DictReader(stream))

    if (len(rows) != trial["ticks"] or trial["binding_lines"] != 1 or
            f"FBT measurement sealed {trial['ticks']} ladder ticks" not in log.splitlines() or
            any(int(row["tick"]) != i for i, row in enumerate(rows, 1))):
        raise ValueError(f"{folder} did not finish a one-brain run")

    if ("interrupt" in folder.name or "Ladder interrupt," in log) and "Reissued inspection" not in log:
        raise ValueError(f"{folder} never interrupted the climb")

    entered = next((i for i, row in enumerate(rows) if row["climbing"] == "True" and row["hull"] == row["target"]
                    and row["goal"] == row["target"]), None)
    if entered is None:
        raise ValueError(f"{folder} never climbed into the target compartment")

    landing = next((i for i in range(entered, len(rows)) if rows[i]["climbing"] == "False"), None)
    if landing is None:
        raise ValueError(f"{folder} did not dismount")

    release = rows[landing]
    gap = float(release["feet"]) - float(release["floor"])
    ascending = float(rows[entered]["feet"]) < 0
    if float(release["feet"]) < -16 or ascending and abs(gap) > 16:
        raise ValueError(f"{folder} dismounted at tick {release['tick']} with feet {release['feet']} and floor {release['floor']}")

    stay = rows[landing:landing + 60]
    if len(stay) != 60 or any(row["hull"] != release["target"] for row in stay):
        raise ValueError(f"{folder} fell back through the hatch")

    if not ascending and (not any(row["ground"] == "True" for row in stay[:15]) or
                          any(float(row["feet"]) < -16 for row in stay)):
        raise ValueError(f"{folder} missed the lower platform")

    if sum(row["ground"] == "True" for row in stay) < 45 or not any(row["activity"] in ("visiting", "Inspect") for row in stay):
        raise ValueError(f"{folder} did not stand and inspect")

    print(f"{folder.name} entered {entered+1}, dismounted {landing+1}, feet {release['feet']}, floor {release['floor']}, held 60 ticks, server exit {trial['exit']}")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Give the result directories of one or more ladder trials")

    for argument in sys.argv[1:]:
        check(Path(argument))
