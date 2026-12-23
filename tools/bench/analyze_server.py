import argparse
import csv
import json
import math
import statistics
from pathlib import Path


def percentile(samples, quantile):
    ordered = sorted(samples)
    return ordered[max(0, math.ceil(quantile * len(ordered)) - 1)]


def summarize(case):
    info = json.loads((case/"run.json").read_text())
    with (case/"process.csv").open() as stream:
        process = list(csv.DictReader(stream))

    row = dict(case=case.name, mode=info["mode"], requested=info["bodies"], warnings=len(info["warnings"]),
               peak_mib=max(int(s["rss_kib"]) for s in process)/1024, forced=info["forced"])
    if info["mode"] == "vanilla":
        if info["elapsed"] and "Ending round (no players left standing)" in (case/"server.log").read_text():
            row.update(timer_ups=7200/info["elapsed"])
        return row

    with (case/"frames.csv").open() as stream:
        frames = [{k: int(v) for k, v in frame.items()} for frame in csv.DictReader(stream)]

    measured = [s for s in frames if s["timed"]]
    if len(measured) < 2:
        row.update(ticks=len(measured), warmup=len(frames))
        return row

    first, last = measured[0], measured[-1]
    hz = first["hz"]
    n = len(measured)-1
    elapsed = (last["start"]-first["start"])/hz

    def growth(key):
        return last[key] - first[key]

    def dist(key, values):
        row[key + "_mean"] = statistics.fmean(values)
        row[key + "_p50"] = statistics.median(values)
        row[key + "_p95"] = percentile(values, 0.95)
        row[key + "_p99"] = percentile(values, 0.99)
        row[key + "_max"] = max(values)

    def series(key, factor=1.0):
        return [s[key]*factor for s in measured]

    deadlines = series("duration", 1000/hz)
    gaps = [(b["start"]-a["start"])*1000/hz for a,b in zip(measured, measured[1:])]
    periods = [(b["start"]-a["end"])*1000/hz for a,b in zip(measured, measured[1:])]
    row.update(ticks=len(measured), warmup=len(frames)-len(measured), bodies_min=min(series("bodies")),
               bound_min=min(series("Bound")), bound_max=max(series("Bound")), learned=last["Learning"],
               cpu_pct=growth("process_ns")/elapsed/1e7, seconds=elapsed, ups=n/elapsed,
               rtf=growth("game_60k")/60000/elapsed, misses=sum(t>1000/60 for t in deadlines),
               intervals_over_25=sum(t>25 for t in gaps), gc_pause_ms=growth("gc100ns")/1e4,
               gen0=growth("gen0"), gen1=growth("gen1"), gen2=growth("gen2"),
               allocated_tick=growth("allocated_all")/n, time_wait_ms=sum(series("WaitUs"))/1000,
               refusals=growth("Refused"), lag_change=growth("Owed")-growth("Steps"),
               debt_end=last["Owed"]-last["Steps"], max_lag=max(series("LagSteps")),
               neural_rtf=growth("Steps")/2000/elapsed, native_ms_per_brain=growth("NativeUs")/max(1,growth("Slices"))/1000,
               save_wall_ms=growth("SaveUs")/1000, saved_mib=growth("SaveBytes")/1048576)
    dist("tick_ms", deadlines)
    dist("cadence_ms", gaps)
    dist("gap_ms", periods)
    dist("thread_ms", series("thread_ns", 1e-6))
    dist("thread_alloc", series("allocated"))
    dist("wait_ms", series("WaitUs", .001))
    dist("spikes", series("Spikes"))
    for key in ("Mod","Index","Sense","Look","Scan","History","Submit","Poll","Apply","Action","Navigate","Social","Dialogue","Hud"):
        dist(key, series(key, 1000/hz))

    if row["bound_min"] > 0:
        row["bridge_per_brain_us"] = (row["Mod_mean"]-row["wait_ms_mean"])*1000/row["bound_min"]

    row["passed"] = not info["forced"] and len(measured)==info["ticks"] and row["ups"]>=59.9 and \
        row["tick_ms_p95"]<=1000/60 and row["bodies_min"]==info["bodies"] and abs(row["lag_change"])<=67 and \
        (info["mode"] not in ("on","off") or row["bound_min"]==info["bodies"] and row["learned"]==(info["mode"]=="on"))
    return row


def table(cases, output):
    rows = [summarize(case) for case in cases]
    if output:
        with output.open("x") as stream:
            writer = csv.DictWriter(stream, fieldnames=list(dict.fromkeys(key for row in rows for key in row)))
            writer.writeheader()
            writer.writerows(rows)

    names = "case bodies_min bound_min ticks ups timer_ups tick_ms_mean tick_ms_p95 tick_ms_p99 tick_ms_max misses gap_ms_max Mod_mean wait_ms_mean max_lag spikes_mean cpu_pct allocated_tick gc_pause_ms peak_mib passed".split()
    print(" ".join(names))
    for row in rows:
        print(" ".join(f"{row[k]:.3f}" if isinstance(row.get(k), float) else str(row.get(k, "-")) for k in names))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("cases", nargs="+", type=Path)
    parser.add_argument("--output", type=Path)
    options = parser.parse_args()
    table(options.cases, options.output)
