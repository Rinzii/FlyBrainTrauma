from pathlib import Path
import struct

import numpy as np


class Graph:
    def __init__(self, path: Path):
        self.path = path
        with path.open("rb") as stream:
            magic, version, count, self.n, self.e, self.checksum, self.source = struct.unpack("<8sIIIIQQ", stream.read(40))
            if (magic, version, count) != (b"FBTGRAPH", 1, 19):
                raise ValueError("expected FBTGRAPH version 1")

            stream.seek(64)
            self.sections = [struct.unpack("<IIQQQQQ", stream.read(48)) for _ in range(count)]

        self.body = self.array(1, "<i8")
        self.sign = self.array(2, "i1")
        self.row = self.array(3, "<u4")
        self.target = self.array(4, "<u4")
        self.weight = self.array(5, "<u2")

    def array(self, section, dtype):
        tag, width, count, offset, size, _, _ = self.sections[section - 1]
        if tag != (section if section < 13 else section + 7) or width != np.dtype(dtype).itemsize or size != count * width:
            raise ValueError(f"invalid section {section}")

        return np.memmap(self.path, dtype=dtype, mode="r", offset=offset, shape=(count,))

    def labels(self, column):
        raw = self.array(13 + column, "u1")
        count, = struct.unpack_from("<I", raw)
        names = []
        offset = 4
        for i in range(count):
            size, = struct.unpack_from("<I", raw, offset)
            offset += 4
            names.append(bytes(raw[offset:offset + size]).decode())
            offset += size

        if offset != len(raw):
            raise ValueError("invalid string table")

        return np.array(names)[self.array(6 + column, ("<u4", "u1", "u1", "<u2", "u1", "u1", "u1")[column])]
