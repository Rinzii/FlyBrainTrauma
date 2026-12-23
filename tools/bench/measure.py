import argparse
import csv
import json
import os
from pathlib import Path
import random
import statistics
import subprocess


def paired(binaries, graph, directory):
    times = {}
    expected = {}
    for trial in range(6):
        pair = ["fbt_bench_scalar", "fbt_bench"]
        if trial % 2:
            pair.reverse()

        for name in pair:
            report = directory / f"{name}-{trial}.json"
            subprocess.run([binaries / name, "--benchmark_min_time=15x", "--benchmark_filter=looming|sugar",
                            "--benchmark_out_format=json", f"--benchmark_out={report}", graph],
                           stdout=subprocess.DEVNULL, check=True)

            for sample in json.loads(report.read_text())["benchmarks"]:
                workload = sample["name"]
                counters = (sample["iterations"], sample["active_at_end"], sample["spikes_per_tick"])
                if expected.setdefault(workload, counters) != counters:
                    raise RuntimeError(f"Activity mismatch in {report}")

                times.setdefault(workload, {}).setdefault(name, []).append(sample["real_time"])

    rng = random.Random(401)
    with (directory / "paired.csv").open("x") as stream:
        writer = csv.writer(stream)
        writer.writerow(["workload", "scalar_ms", "packed_ms", "median_ratio", "p025", "p975"])
        for workload, samples in times.items():
            scalar = samples["fbt_bench_scalar"]
            packed = samples["fbt_bench"]
            ratios = [a / b for a, b in zip(scalar, packed)]
            boot = sorted(statistics.median(rng.choices(ratios, k=len(ratios))) for _ in range(10000))
            writer.writerow([workload, statistics.median(scalar), statistics.median(packed),
                             statistics.median(ratios), boot[250], boot[9749]])


def cases():
    for workers in [1, 2, 4, 8, 9]:
        for count in [8, 32]:
            yield workers, "mixed", count, 300, 60

    for count in [1, 16, 48, 64, 80, 96, 128, 256, 512, 128, 64]:
        yield 9, "mixed", count, 300, 60

    for count in [1, 4, 8, 16, 24, 32, 64, 128, 256, 512]:
        yield 9, "stress", count, 60, 30

    for count in [64, 128, 256, 512]:
        yield 9, "seek", count, 120, 30
        yield 9, "idle", count, 300, 60


def sweep(binaries, graph, directory):
    digests = {}
    with (directory / "scaling.csv").open("x") as stream:
        for workers, mode, count, frames, warmup in cases():
            output = subprocess.check_output([binaries / "fbt_scale", graph, mode, str(count), str(frames), str(warmup)],
                                             env=dict(os.environ, FBT_WORKERS=str(workers)), text=True)
            header, row = output.splitlines()
            if not digests:
                print(header, file=stream)

            values = dict(zip(header.split(","), row.split(",")))
            key = (mode, count, frames, warmup)
            digest = values["checksum"]
            if digests.setdefault(key, digest) != digest:
                raise RuntimeError(f"Neural output mismatch for {key}")

            print(row, file=stream, flush=True)
            print(row, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("build", type=Path)
    parser.add_argument("graph", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    args.output.mkdir()
    paired(args.build / "tools", args.graph, args.output)
    sweep(args.build / "tools", args.graph, args.output)
