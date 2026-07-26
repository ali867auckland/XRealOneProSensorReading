"""Reader for XREAL head pose binaries (headpose_*.bin, magic HEADPOSE, version 1).

Written by HeadTrackingConsumer.cs. Layout (little-endian):
  Header: magic "HEADPOSE" (8s) + version (int32)
  Sample (60 bytes):
    frame_index    uint32
    unity_time     float32
    timestamp_ns   int64     -- session stopwatch clock (see xreal_sync.py)
    pos x,y,z      float32*3 -- Unity world space (left-handed, Y-up)
    rot x,y,z,w    float32*4
    tracking_state uint32    -- bit0 Position, bit1 Rotation (3 = 6DoF valid)
    confidence     float32
    error_flags    uint32
"""
import struct
from bisect import bisect_left
from dataclasses import dataclass


@dataclass
class HeadPose:
    frame_index: int
    unity_time: float
    timestamp_ns: int
    position: tuple          # (x, y, z)
    rotation: tuple          # (x, y, z, w)
    tracking_state: int
    confidence: float
    error_flags: int

    @property
    def is_6dof(self) -> bool:
        return (self.tracking_state & 0b11) == 0b11


class XrealHeadPoseReader:
    MAGIC_HEADER = b"HEADPOSE"
    SAMPLE_STRUCT = struct.Struct("<If q 3f 4f I f I")
    SAMPLE_SIZE = SAMPLE_STRUCT.size  # 60

    def __init__(self, path):
        self.path = path
        self.version = None
        self._f = None
        self._offsets = []
        self._timestamps = []

    # -- context manager --
    def __enter__(self):
        self._f = open(self.path, "rb")
        self._read_header()
        return self

    def __exit__(self, *exc):
        self._f.close()
        return False

    def _read_header(self):
        magic = self._f.read(8)
        if magic != self.MAGIC_HEADER:
            raise ValueError(f"Bad magic {magic!r}, expected {self.MAGIC_HEADER!r}")
        (self.version,) = struct.unpack("<i", self._f.read(4))
        self._data_start = self._f.tell()

    # -- indexing --
    def index_all(self):
        self._f.seek(self._data_start)
        self._offsets, self._timestamps = [], []
        while True:
            off = self._f.tell()
            raw = self._f.read(self.SAMPLE_SIZE)
            if len(raw) < self.SAMPLE_SIZE:
                break
            ts = struct.unpack_from("<q", raw, 8)[0]
            self._offsets.append(off)
            self._timestamps.append(ts)
        return len(self._offsets)

    @property
    def pose_count(self):
        return len(self._offsets)

    @property
    def timestamps(self):
        return self._timestamps

    # -- access --
    def get_pose(self, i) -> HeadPose:
        self._f.seek(self._offsets[i])
        return self._parse(self._f.read(self.SAMPLE_SIZE))

    def find_pose_by_timestamp(self, ts_ns, tolerance_ns=None) -> "HeadPose | None":
        if not self._timestamps:
            return None
        i = bisect_left(self._timestamps, ts_ns)
        candidates = [j for j in (i - 1, i) if 0 <= j < len(self._timestamps)]
        best = min(candidates, key=lambda j: abs(self._timestamps[j] - ts_ns))
        if tolerance_ns is not None and abs(self._timestamps[best] - ts_ns) > tolerance_ns:
            return None
        return self.get_pose(best)

    def read_poses(self):
        """Iterate all poses sequentially."""
        self._f.seek(self._data_start)
        while True:
            raw = self._f.read(self.SAMPLE_SIZE)
            if len(raw) < self.SAMPLE_SIZE:
                break
            yield self._parse(raw)

    def _parse(self, raw) -> HeadPose:
        v = self.SAMPLE_STRUCT.unpack(raw)
        return HeadPose(
            frame_index=v[0], unity_time=v[1], timestamp_ns=v[2],
            position=(v[3], v[4], v[5]),
            rotation=(v[6], v[7], v[8], v[9]),
            tracking_state=v[10], confidence=v[11], error_flags=v[12],
        )


if __name__ == "__main__":
    import sys
    with XrealHeadPoseReader(sys.argv[1]) as r:
        n = r.index_all()
        print(f"version={r.version} poses={n}")
        if n:
            first, last = r.get_pose(0), r.get_pose(n - 1)
            dur = (last.timestamp_ns - first.timestamp_ns) / 1e9
            print(f"duration={dur:.1f}s (~{n / dur:.0f} Hz)" if dur > 0 else "")
            print("first:", first)
