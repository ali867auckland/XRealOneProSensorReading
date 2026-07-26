"""Reader for XREAL audio binaries (audio_*.bin, magic MLAUDCAP, version 1).

Written by AudioCaptureConsumer.cs (same chunked layout convention as the ML2
audio format). Layout (little-endian):
  Header: magic "MLAUDCAP" (8s) + version (int32) + sample_rate (int32)
          + channels (int32) + bits_per_sample (int32) = 16
  Chunk (variable size):
    frame_index   uint32
    unity_time    float32
    timestamp_ns  int64   -- session stopwatch clock (see xreal_sync.py)
    num_samples   uint32  -- per channel
    pcm           int16[num_samples * channels]
"""
import struct
import wave
from dataclasses import dataclass, field


CHUNK_HEAD = struct.Struct("<If q I")  # 20 bytes


@dataclass
class AudioChunk:
    frame_index: int
    unity_time: float
    timestamp_ns: int
    num_samples: int
    pcm: bytes = field(repr=False, default=b"")  # int16 little-endian


class XrealAudioReader:
    MAGIC_HEADER = b"MLAUDCAP"

    def __init__(self, path):
        self.path = path
        self.version = None
        self.sample_rate = None
        self.channels = None
        self.bits_per_sample = None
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
        self.version, self.sample_rate, self.channels, self.bits_per_sample = \
            struct.unpack("<iiii", self._f.read(16))
        self._data_start = self._f.tell()

    def index_chunks(self):
        import os
        size = os.fstat(self._f.fileno()).st_size
        self._f.seek(self._data_start)
        self._offsets, self._timestamps = [], []
        while True:
            off = self._f.tell()
            raw = self._f.read(CHUNK_HEAD.size)
            if len(raw) < CHUNK_HEAD.size:
                break
            _, _, ts, n = CHUNK_HEAD.unpack(raw)
            payload = n * self.channels * 2
            if off + CHUNK_HEAD.size + payload > size:
                break  # truncated final chunk
            self._f.seek(payload, 1)
            self._offsets.append(off)
            self._timestamps.append(ts)
        return len(self._offsets)

    @property
    def chunk_count(self):
        return len(self._offsets)

    @property
    def timestamps(self):
        return self._timestamps

    def get_chunk(self, i) -> AudioChunk:
        self._f.seek(self._offsets[i])
        raw = self._f.read(CHUNK_HEAD.size)
        fi, ut, ts, n = CHUNK_HEAD.unpack(raw)
        pcm = self._f.read(n * self.channels * 2)
        return AudioChunk(fi, ut, ts, n, pcm)

    def read_chunks(self):
        for i in range(len(self._offsets)):
            yield self.get_chunk(i)

    def to_wav(self, out_path):
        """Export the entire recording to a standard WAV file."""
        if not self._offsets:
            self.index_chunks()
        with wave.open(out_path, "wb") as w:
            w.setnchannels(self.channels)
            w.setsampwidth(self.bits_per_sample // 8)
            w.setframerate(self.sample_rate)
            for chunk in self.read_chunks():
                w.writeframes(chunk.pcm)
        return out_path

    def total_duration_sec(self):
        if not self._offsets:
            self.index_chunks()
        total = sum(self.get_chunk(i).num_samples for i in range(len(self._offsets)))
        return total / float(self.sample_rate)


if __name__ == "__main__":
    import sys
    with XrealAudioReader(sys.argv[1]) as r:
        n = r.index_chunks()
        print(f"version={r.version} {r.sample_rate}Hz ch={r.channels} "
              f"bits={r.bits_per_sample} chunks={n} duration={r.total_duration_sec():.1f}s")
        if len(sys.argv) > 2:
            print("wrote", r.to_wav(sys.argv[2]))
