"""Reader for XREAL RGB binaries (rgbpose_*.bin, magic RGBPOSE, version 10 = JPEG).

Written by RGBCameraConsumer.cs. Layout (little-endian):
  Header: magic "RGBPOSE\\0" (8s) + version (int32) = 10 + width (int32)
          + height (int32) + format (int32) = 2 (JPEG)
  Frame (variable size):
    frame_index   uint32
    unity_time    float32
    timestamp_ns  int64      -- session stopwatch clock (see xreal_sync.py)
    pos x,y,z     float32*3  -- HEAD pose at capture (apply head->Eye extrinsic offline)
    rot x,y,z,w   float32*4
    fx,fy,cx,cy   float32*4  -- zeros until offline calibration
    device_ts     int64      -- XREALRGBCameraTexture.GetTimeStamp() raw value
    data_size     uint32
    jpeg_bytes    uint8[data_size]

decode() needs opencv-python (or pillow as fallback); metadata access does not.
"""
import struct
from bisect import bisect_left
from dataclasses import dataclass, field


FIXED_STRUCT = struct.Struct("<If q 3f 4f 4f q I")  # everything before jpeg bytes
FIXED_SIZE = FIXED_STRUCT.size  # 60


@dataclass
class RgbFrame:
    frame_index: int
    unity_time: float
    timestamp_ns: int
    position: tuple
    rotation: tuple
    intrinsics: tuple        # (fx, fy, cx, cy) — zeros until calibrated
    device_timestamp: int
    jpeg: bytes = field(repr=False, default=b"")

    def decode(self):
        """JPEG -> numpy BGR image (cv2) or RGB (PIL fallback)."""
        try:
            import cv2
            import numpy as np
            return cv2.imdecode(np.frombuffer(self.jpeg, dtype=np.uint8), cv2.IMREAD_COLOR)
        except ImportError:
            from io import BytesIO
            from PIL import Image
            import numpy as np
            return np.asarray(Image.open(BytesIO(self.jpeg)))


class XrealRgbReader:
    MAGIC_HEADER = b"RGBPOSE\x00"
    FORMAT_JPEG = 2

    def __init__(self, path):
        self.path = path
        self.version = None
        self.width = None
        self.height = None
        self.format = None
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
        self.version, self.width, self.height, self.format = struct.unpack("<iiii", self._f.read(16))
        if self.format != self.FORMAT_JPEG:
            raise ValueError(f"Unsupported payload format {self.format} (expected 2=JPEG)")
        self._data_start = self._f.tell()

    def index_frames(self):
        """Walk the file once, recording frame offsets and timestamps."""
        self._f.seek(self._data_start)
        self._offsets, self._timestamps = [], []
        while True:
            off = self._f.tell()
            raw = self._f.read(FIXED_SIZE)
            if len(raw) < FIXED_SIZE:
                break
            ts = struct.unpack_from("<q", raw, 8)[0]
            data_size = struct.unpack_from("<I", raw, FIXED_SIZE - 4)[0]
            self._f.seek(data_size, 1)  # skip jpeg payload
            if self._f.tell() > self._file_size():
                break  # truncated final frame (app killed mid-write)
            self._offsets.append(off)
            self._timestamps.append(ts)
        return len(self._offsets)

    def _file_size(self):
        import os
        return os.fstat(self._f.fileno()).st_size

    @property
    def frame_count(self):
        return len(self._offsets)

    @property
    def timestamps(self):
        return self._timestamps

    def get_frame(self, i, with_jpeg=True) -> RgbFrame:
        self._f.seek(self._offsets[i])
        raw = self._f.read(FIXED_SIZE)
        frame = self._parse_fixed(raw)
        data_size = struct.unpack_from("<I", raw, FIXED_SIZE - 4)[0]
        if with_jpeg:
            frame.jpeg = self._f.read(data_size)
        return frame

    def find_frame_by_timestamp(self, ts_ns, tolerance_ns=None, with_jpeg=True):
        if not self._timestamps:
            return None
        i = bisect_left(self._timestamps, ts_ns)
        candidates = [j for j in (i - 1, i) if 0 <= j < len(self._timestamps)]
        best = min(candidates, key=lambda j: abs(self._timestamps[j] - ts_ns))
        if tolerance_ns is not None and abs(self._timestamps[best] - ts_ns) > tolerance_ns:
            return None
        return self.get_frame(best, with_jpeg=with_jpeg)

    def _parse_fixed(self, raw) -> RgbFrame:
        v = FIXED_STRUCT.unpack(raw)
        return RgbFrame(
            frame_index=v[0], unity_time=v[1], timestamp_ns=v[2],
            position=(v[3], v[4], v[5]),
            rotation=(v[6], v[7], v[8], v[9]),
            intrinsics=(v[10], v[11], v[12], v[13]),
            device_timestamp=v[14],
        )


if __name__ == "__main__":
    import sys
    with XrealRgbReader(sys.argv[1]) as r:
        n = r.index_frames()
        print(f"version={r.version} {r.width}x{r.height} format={r.format} frames={n}")
        if n:
            first, last = r.get_frame(0, with_jpeg=False), r.get_frame(n - 1, with_jpeg=False)
            dur = (last.timestamp_ns - first.timestamp_ns) / 1e9
            if dur > 0:
                print(f"duration={dur:.1f}s fps={n / dur:.1f}")
            f0 = r.get_frame(0)
            print(f"first frame jpeg={len(f0.jpeg)} bytes, device_ts={f0.device_timestamp}")
