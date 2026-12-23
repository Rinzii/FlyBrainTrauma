from __future__ import annotations

import argparse
import hashlib
from pathlib import Path
import struct

import numpy as np
import pyarrow as pa
import pyarrow.feather as feather

from fbg import Graph


def verify(path, digest):
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
            raise ValueError(f"unexpected MaleCNS v1.0 file {path}")


def positions(annotations, graph):
    table = feather.read_table(annotations, columns=["bodyId", "somaLocation"])
    body = table.column(0).to_numpy()
    if len(np.unique(body)) != len(body):
        raise ValueError("non-unique body mapping")

    by_id = dict(zip(body, table.column(1).to_pylist(), strict=True))
    xyz = [by_id.get(i) for i in graph.body]
    print(f"{len(set(graph.body).difference(by_id))} unannotated body IDs", flush=True)
    return np.array([point if point else [-1, -1, -1] for point in xyz], dtype="<i4")


def build(graph, annotations, partners, output):
    verify(annotations, "2177e246113e4cfbf1e7772ec37c6da1955ff22e8063d0b1f833101f99a9a3b2")
    verify(partners, "959d8ef4173b35382a3e6acfaf5167c795b6d10b877572d146af04e1b487bc07")
    soma = positions(annotations, graph)
    keys = (np.repeat(np.arange(graph.n, dtype=np.int64), np.diff(graph.row)) << 18) | graph.target
    if graph.n >= 1 << 18 or np.any(np.diff(keys) <= 0):
        raise ValueError("expected sorted MaleCNS CSR")

    stream = pa.ipc.open_file(pa.memory_map(str(partners), "r"))
    regions = stream.get_batch(0).column(10).dictionary
    roi = np.zeros((graph.n, len(regions)), dtype="<u4")
    locations = np.zeros((graph.n, 3), dtype="<i8")
    endpoints = np.zeros(graph.n, dtype="<u4")
    starts = np.cumsum(graph.weight, dtype=np.int64)
    cursor = np.zeros(graph.e, dtype=np.int64)
    cursor[1:] = starts[:-1]
    contacts = output / "contacts.bin"
    with contacts.open("xb") as file:
        file.write(struct.pack("<8sQIIQ", b"FBTPAIR1", graph.checksum, graph.n, graph.e, starts[-1]))

    sites = np.memmap(contacts, mode="r+", dtype="<u8", offset=32, shape=(int(starts[-1]), 2))
    for batch_id in range(stream.num_record_batches):
        batch = stream.get_batch(batch_id)
        if not batch.column(10).dictionary.equals(regions) or batch.column(10).null_count:
            raise ValueError("inconsistent ROI dictionary")

        left = batch.column(3).to_numpy()
        right = batch.column(8).to_numpy()
        pre = np.minimum(np.searchsorted(graph.body, left), graph.n - 1)
        post = np.minimum(np.searchsorted(graph.body, right), graph.n - 1)
        selected = np.flatnonzero((graph.body[pre] == left) & (graph.body[post] == right))
        links = (pre[selected] << 18) | post[selected]
        edge = np.minimum(np.searchsorted(keys, links), graph.e - 1)
        keep = keys[edge] == links
        selected = selected[keep]
        edge = edge[keep]
        order = np.argsort(edge, kind="stable")
        edge = edge[order]
        selected = selected[order]
        if not edge.size:
            continue

        run = np.r_[0, np.flatnonzero(np.diff(edge)) + 1]
        counts = np.diff(np.r_[run, len(edge)])
        offsets = np.repeat(cursor[edge[run]] - run, counts) + np.arange(len(edge))
        cursor[edge[run]] += counts
        if np.any(cursor[edge[run]] > starts[edge[run]]):
            raise ValueError(f"excess contacts at batch {batch_id}")

        labels = batch.column(10).indices.to_numpy()[selected]
        np.add.at(roi, (post[selected], labels), 1)
        for j, neurons in enumerate((pre[selected], post[selected])):
            packed = labels.astype(np.uint64) << 54
            np.add.at(endpoints, neurons, 1)
            for axis in range(3):
                coordinates = batch.column(j * 5 + axis).to_numpy()[selected]
                if np.any((coordinates < 0) | (coordinates >= 1 << 18)):
                    raise ValueError(f"coordinate overflow at batch {batch_id}")

                np.add.at(locations[:, axis], neurons, coordinates)
                packed |= coordinates.astype(np.uint64) << (axis * 18)

            sites[offsets, j] = packed

        if batch_id % 250 == 0:
            print(f"batches {batch_id} / {stream.num_record_batches}", flush=True)

    sites.flush()
    if not np.array_equal(cursor, starts):
        raise ValueError(f"missing contacts on {np.count_nonzero(cursor != starts)} connections")

    centroids = (locations / np.maximum(1, endpoints[:, None])).astype("<f4")
    centroids[endpoints == 0] = -1
    neurons, regions_index = np.nonzero(roi)
    histogram = np.empty(len(neurons), dtype=[("neuron", "<u4"), ("region", "<u2"), ("count", "<u4")])
    histogram["neuron"] = neurons
    histogram["region"] = regions_index
    histogram["count"] = roi[neurons, regions_index]
    with (output / "atlas.bin").open("xb") as file:
        file.write(struct.pack("<8sQIIII", b"FBTATLS1", graph.checksum, graph.n, graph.e, len(regions), len(histogram)))
        for name in regions.to_pylist():
            utf8 = name.encode()
            file.write(struct.pack("<H", len(utf8)))
            file.write(utf8)

        soma.tofile(file)
        centroids.tofile(file)
        histogram.tofile(file)

    print(f"{graph.n} bodies, {(soma[:, 0] >= 0).sum()} somata, {(endpoints > 0).sum()} centroids, {len(regions)} regions, {len(histogram)} memberships, {starts[-1]} verified contacts")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("graph", type=Path)
    parser.add_argument("annotations", type=Path)
    parser.add_argument("partners", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    build(Graph(args.graph), args.annotations, args.partners, args.output)
