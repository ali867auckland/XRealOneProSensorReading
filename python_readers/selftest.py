"""Self-test: generate synthetic binaries in the exact layouts the Unity
consumers write, then parse them back with the readers. Run:

    python selftest.py

Exits 0 with 'ALL OK' if every reader round-trips correctly.
"""
import io
import os
import struct
import sys
import tempfile

from xreal_headpose_reader import XrealHeadPoseReader
from xreal_imu_reader import XrealImuReader
from xreal_rgb_reader import XrealRgbReader
from xreal_audio_reader import XrealAudioReader
from xreal_sync import SessionSync

# A tiny valid JPEG (1x1 px) for the RGB payload test
TINY_JPEG = bytes.fromhex(
    "ffd8ffe000104a46494600010100000100010000ffdb004300080606070605080707"
    "07090908080a0c140d0c0b0b0c1912130f141d1a1f1e1d1a1c1c20242e2720222c23"
    "1c1c2837292c30313434341f27393d38323c2e333432ffc0000b080001000101011100"
    "ffc4001f0000010501010101010100000000000000000102030405060708090a0bffc4"
    "00b5100002010303020403050504040000017d01020300041105122131410613516107"
    "227114328191a1082342b1c11552d1f02433627282090a161718191a25262728292a34"
    "35363738393a434445464748494a535455565758595a636465666768696a7374757677"
    "78797a838485868788898a92939495969798999aa2a3a4a5a6a7a8a9aab2b3b4b5b6b7"
    "b8b9bac2c3c4c5c6c7c8c9cad2d3d4d5d6d7d8d9dae1e2e3e4e5e6e7e8e9eaf1f2f3f4"
    "f5f6f7f8f9faffda0008010100003f00fbfa28a2803fffd9"
)

NS = 1_000_000  # 1 ms in ns


def make_headpose(path, n=100):
    with open(path, "wb") as f:
        f.write(b"HEADPOSE" + struct.pack("<i", 1))
        for i in range(n):
            f.write(struct.pack("<If q 3f 4f I f I",
                                i, i * 0.0166, 1000 + i * 16 * NS,
                                0.1 * i, 1.6, -0.2 * i,
                                0.0, 0.0, 0.0, 1.0,
                                3, 1.0, 0))
    return n


def make_imu(path, n=500):
    with open(path, "wb") as f:
        f.write(b"IMURAW\x00\x00" + struct.pack("<ii", 1, 0))
        for i in range(n):
            f.write(struct.pack("<If q 9f 3q 3B",
                                i, i * 0.001, 2000 + i * NS,
                                0.1, -9.8, 0.2,
                                0.01, 0.02, -0.03,
                                25.0, -10.0, 40.0,
                                7_000_000 + i * NS, 7_000_000 + i * NS, 6_500_000,
                                1, 1, 1))
    return n


def make_rgb(path, n=10, w=2048, h=1512):
    with open(path, "wb") as f:
        f.write(b"RGBPOSE\x00" + struct.pack("<iiii", 10, w, h, 2))
        for i in range(n):
            f.write(struct.pack("<If q 3f 4f 4f q I",
                                i, i / 15.0, 3000 + i * 66 * NS,
                                0.0, 1.6, 0.0,
                                0.0, 0.0, 0.0, 1.0,
                                0.0, 0.0, 0.0, 0.0,
                                987654321 + i,
                                len(TINY_JPEG)))
            f.write(TINY_JPEG)
    return n


def make_audio(path, n_chunks=20, rate=48000, chunk=4800):
    with open(path, "wb") as f:
        f.write(b"MLAUDCAP" + struct.pack("<iiii", 1, rate, 1, 16))
        for i in range(n_chunks):
            f.write(struct.pack("<If q I", i, i * 0.1, 4000 + i * 100 * NS, chunk))
            f.write(struct.pack(f"<{chunk}h", *([100, -100] * (chunk // 2))))
    return n_chunks


def make_sync(path):
    with open(path, "w") as f:
        f.write("unix_start_ms=1784900000000\n")
        f.write("timestamp_ns_at_start=1000\n")
        f.write("unity_start_time=1.0\n")
        f.write("device=xreal_one_pro\n")


def main():
    d = tempfile.mkdtemp(prefix="xreal_selftest_")
    ok = True

    def check(name, cond, detail=""):
        nonlocal ok
        status = "OK " if cond else "FAIL"
        if not cond:
            ok = False
        print(f"  [{status}] {name} {detail}")

    print("headpose:")
    p = os.path.join(d, "headpose_test.bin")
    n = make_headpose(p)
    with XrealHeadPoseReader(p) as r:
        check("count", r.index_all() == n)
        pose = r.get_pose(50)
        check("fields", pose.frame_index == 50 and pose.is_6dof
              and abs(pose.position[1] - 1.6) < 1e-6)
        found = r.find_pose_by_timestamp(1000 + 50 * 16 * NS + 3 * NS)
        check("ts lookup", found is not None and found.frame_index == 50)

    print("imu:")
    p = os.path.join(d, "glasses_imu_test.bin")
    n = make_imu(p)
    with XrealImuReader(p) as r:
        check("count", r.index_all() == n)
        s = r.get_sample(10)
        check("fields", abs(s.accel[1] + 9.8) < 1e-5 and s.mag_valid
              and s.accel_ts == 7_000_000 + 10 * NS)
        check("struct size", XrealImuReader.SAMPLE_SIZE == 79,
              f"(got {XrealImuReader.SAMPLE_SIZE})")

    print("rgb:")
    p = os.path.join(d, "rgbpose_test.bin")
    n = make_rgb(p)
    with XrealRgbReader(p) as r:
        check("count", r.index_frames() == n)
        fr = r.get_frame(5)
        check("fields", fr.device_timestamp == 987654321 + 5
              and fr.jpeg == TINY_JPEG and r.width == 2048)
        no_jpeg = r.get_frame(3, with_jpeg=False)
        check("metadata-only", no_jpeg.jpeg == b"" and no_jpeg.frame_index == 3)

    print("audio:")
    p = os.path.join(d, "audio_test.bin")
    n = make_audio(p)
    with XrealAudioReader(p) as r:
        check("count", r.index_chunks() == n)
        check("duration", abs(r.total_duration_sec() - 2.0) < 1e-6)
        wav = r.to_wav(os.path.join(d, "test.wav"))
        check("wav export", os.path.getsize(wav) > 20 * 4800 * 2)

    print("sync:")
    p = os.path.join(d, "sync_test.txt")
    make_sync(p)
    s = SessionSync(p)
    check("mapping", abs(s.to_unix_ms(1000 + 5_000_000_000) - 1784900005000.0) < 1e-3)

    print("\nALL OK" if ok else "\nFAILURES — see above")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
