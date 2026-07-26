"""Reader for XREAL IMU binaries (glasses_imu_*.bin AND phone_imu_*.bin —
identical layout, magic IMURAW, version 1). Written by GlassesImuConsumer.cs /
PhoneImuConsumer.cs.

Layout (little-endian):
  Header: magic "IMURAW\\0\\0" (8s) + version (int32) + target_rate_hz (int32; 0 = full rate)
  Sample (79 bytes):
    frame_index   uint32
    unity_time    float32
    timestamp_ns  int64     -- session stopwatch clock (cross-stream sync; see xreal_sync.py)
    accel x,y,z   float32*3 -- m/s^2
    gyro  x,y,z   float32*3 -- rad/s
    mag   x,y,z   float32*3 -- units undocumented (glasses); uT (phone)
    accel_ts      int64     -- SENSOR-NATIVE clock: glasses device ns / Android boottime ns
    gyro_ts       int64
    mag_ts        int64
    accel_valid   uint8
    gyro_valid    uint8
    mag_valid     uint8

NOTE on axes (glasses stream): values are recorded in WIRE order from the TCP
protocol with no axis remap. Community drivers disagree on the target frame;
apply your own remap here if needed (see GlassesImuConsumer.cs header).
"""
import struct
from bisect import bisect_left
from dataclasses import dataclass


@dataclass
class ImuSample:
    frame_index: int
    unity_time: float
    timestamp_ns: int
    accel: tuple
    gyro: tuple
    mag: tuple
    accel_ts: int
    gyro_ts: int
    mag_ts: int
    accel_valid: bool
    gyro_valid: bool
    mag_valid: bool


class XrealImuReader:
    MAGIC_HEADER = b"IMURAW\x00\x00"
    SAMPLE_STRUCT = struct.Struct("<If q 9f 3q 3B")
    SAMPLE_SIZE = SAMPLE_STRUCT.size  # 79

    def __init__(self, path):
        self.path = path
        self.version = None
        self.target_rate_hz = None
        self._f = None
        self._offsets = []
        self._timestamps = []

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
        self.version, self.target_rate_hz = struct.unpack("<ii", self._f.read(8))
        self._data_start = self._f.tell()

    def index_all(self):
        self._f.seek(self._data_start)
        self._offsets, self._timestamps = [], []
        while True:
            off = self._f.tell()
            raw = self._f.read(self.SAMPLE_SIZE)
            if len(raw) < self.SAMPLE_SIZE:
                break
            self._offsets.append(off)
            self._timestamps.append(struct.unpack_from("<q", raw, 8)[0])
        return len(self._offsets)

    @property
    def sample_count(self):
        return len(self._offsets)

    @property
    def timestamps(self):
        return self._timestamps

    def get_sample(self, i) -> ImuSample:
        self._f.seek(self._offsets[i])
        return self._parse(self._f.read(self.SAMPLE_SIZE))

    def find_sample_by_timestamp(self, ts_ns, tolerance_ns=None):
        if not self._timestamps:
            return None
        i = bisect_left(self._timestamps, ts_ns)
        candidates = [j for j in (i - 1, i) if 0 <= j < len(self._timestamps)]
        best = min(candidates, key=lambda j: abs(self._timestamps[j] - ts_ns))
        if tolerance_ns is not None and abs(self._timestamps[best] - ts_ns) > tolerance_ns:
            return None
        return self.get_sample(best)

    def read_samples(self):
        self._f.seek(self._data_start)
        while True:
            raw = self._f.read(self.SAMPLE_SIZE)
            if len(raw) < self.SAMPLE_SIZE:
                break
            yield self._parse(raw)

    def _parse(self, raw) -> ImuSample:
        v = self.SAMPLE_STRUCT.unpack(raw)
        return ImuSample(
            frame_index=v[0], unity_time=v[1], timestamp_ns=v[2],
            accel=(v[3], v[4], v[5]), gyro=(v[6], v[7], v[8]), mag=(v[9], v[10], v[11]),
            accel_ts=v[12], gyro_ts=v[13], mag_ts=v[14],
            accel_valid=bool(v[15]), gyro_valid=bool(v[16]), mag_valid=bool(v[17]),
        )


if __name__ == "__main__":
    import sys
    with XrealImuReader(sys.argv[1]) as r:
        n = r.index_all()
        print(f"version={r.version} target_rate={r.target_rate_hz} samples={n}")
        if n:
            first, last = r.get_sample(0), r.get_sample(n - 1)
            dur = (last.timestamp_ns - first.timestamp_ns) / 1e9
            if dur > 0:
                print(f"duration={dur:.1f}s effective_rate={n / dur:.0f} Hz")
            print("first:", first)
