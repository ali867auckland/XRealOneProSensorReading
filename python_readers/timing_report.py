"""Per-session timing report for XREAL capture sessions.

Analyzes the timing data every stream already records — the session-clock
preamble timestamps plus each sensor's native clock — and reports:

  per stream : count, duration, effective rate, inter-sample jitter
               (mean/median/p99/max dt), gap count (dt > 3x median)
  per native clock : drift vs the session clock (ppm, from a least-squares
               fit), arrival jitter (fit residuals), and for the RGB
               device_timestamp an automatic guess of its units
  audio      : true audio-hardware sample rate vs nominal (ppm)
  cross-stream : common overlap window, per-stream coverage, and a suggested
               nearest-neighbour tolerance for the visualizer

Usage:
    python timing_report.py --session ./session_20260725/          # auto-discover
    python timing_report.py --headpose headpose_x.bin --rgb rgbpose_x.bin
    python timing_report.py --selftest                             # synthetic check
    ... [--json report.json]

Pure standard library — no numpy required.
"""
import argparse
import glob
import json
import math
import os
import statistics
import struct
import sys

from xreal_headpose_reader import XrealHeadPoseReader
from xreal_imu_reader import XrealImuReader
from xreal_rgb_reader import XrealRgbReader
from xreal_audio_reader import XrealAudioReader
from xreal_sync import SessionSync


# --------------------------------------------------------------------- maths

def dt_stats(ts_ns):
    """Inter-sample interval statistics for a sorted list of ns timestamps."""
    if len(ts_ns) < 2:
        return None
    dts = [b - a for a, b in zip(ts_ns, ts_ns[1:])]
    dts_ms = sorted(d / 1e6 for d in dts)
    n = len(dts_ms)
    median = dts_ms[n // 2]
    duration_s = (ts_ns[-1] - ts_ns[0]) / 1e9
    gap_threshold = 3 * median
    gaps = [d for d in dts_ms if d > gap_threshold and median > 0]
    return {
        "count": len(ts_ns),
        "duration_s": round(duration_s, 3),
        "rate_hz": round((len(ts_ns) - 1) / duration_s, 2) if duration_s > 0 else None,
        "dt_ms": {
            "mean": round(statistics.fmean(dts_ms), 4),
            "median": round(median, 4),
            "std": round(statistics.pstdev(dts_ms), 4),
            "p99": round(dts_ms[min(n - 1, int(n * 0.99))], 4),
            "max": round(dts_ms[-1], 4),
        },
        "gaps_over_3x_median": len(gaps),
        "largest_gap_ms": round(max(gaps), 2) if gaps else 0.0,
    }


def linfit(xs, ys):
    """Least-squares y = a*x + b. Returns (a, b, r2). Pure python."""
    n = len(xs)
    if n < 2:
        return None
    mx, my = statistics.fmean(xs), statistics.fmean(ys)
    sxx = sum((x - mx) ** 2 for x in xs)
    if sxx == 0:
        return None
    sxy = sum((x - mx) * (y - my) for x, y in zip(xs, ys))
    a = sxy / sxx
    b = my - a * mx
    syy = sum((y - my) ** 2 for y in ys)
    r2 = (sxy * sxy) / (sxx * syy) if syy > 0 else 1.0
    return a, b, r2


def drift_analysis(session_ns, native_ts, native_unit_ns=1.0):
    """Fit native clock against session clock. slope==1 means perfect lockstep;
    (slope-1)*1e6 is drift in ppm. Residual std = arrival jitter (ms)."""
    fit = linfit(session_ns, [t * native_unit_ns for t in native_ts])
    if fit is None:
        return None
    a, b, r2 = fit
    resid = [
        (t * native_unit_ns - (a * s + b)) / 1e6
        for s, t in zip(session_ns, native_ts)
    ]
    return {
        "slope": round(a, 9),
        "drift_ppm": round((a - 1.0) * 1e6, 2),
        "r2": round(r2, 6),
        "residual_std_ms": round(statistics.pstdev(resid), 4),
    }


def infer_time_unit(session_ns, native_ts):
    """Guess the units of an undocumented native timestamp by comparing its
    advance rate to the session clock (ns). Returns (name, ns_per_unit)."""
    fit = linfit(session_ns, native_ts)
    if fit is None or fit[0] <= 0:
        return ("unknown/non-monotonic", None)
    slope = fit[0]  # native units per session ns
    for name, ns_per_unit in [("ns", 1.0), ("us", 1e3), ("ms", 1e6), ("s", 1e9)]:
        if 0.5 < slope * ns_per_unit < 2.0:
            return (name, ns_per_unit)
    return (f"unknown (slope {slope:.3e}/ns — maybe a frame counter)", None)


# ------------------------------------------------------------------- streams

def analyze_headpose(path):
    with XrealHeadPoseReader(path) as r:
        r.index_all()
        ts = r.timestamps
        not_6dof = sum(1 for p in r.read_poses() if not p.is_6dof)
        out = {"file": os.path.basename(path), "session_clock": dt_stats(ts)}
        out["samples_not_6dof"] = not_6dof
        return out, ts


def analyze_imu(path, label):
    with XrealImuReader(path) as r:
        r.index_all()
        ts = r.timestamps
        native = [s.accel_ts for s in r.read_samples()]
        out = {"file": os.path.basename(path), "session_clock": dt_stats(ts)}
        good = [(s, n) for s, n in zip(ts, native) if n != 0]
        if len(good) > 10:
            s_ns = [g[0] for g in good]
            n_ts = [g[1] for g in good]
            # native clocks here are already nanoseconds (glasses device / Android boottime)
            out["native_clock"] = drift_analysis(s_ns, n_ts, 1.0)
            out["native_clock"]["true_rate_hz"] = (
                round((len(n_ts) - 1) / ((n_ts[-1] - n_ts[0]) / 1e9), 2)
                if n_ts[-1] > n_ts[0] else None)
        return out, ts


def analyze_rgb(path):
    with XrealRgbReader(path) as r:
        r.index_frames()
        ts = r.timestamps
        native, sizes = [], []
        for i in range(r.frame_count):
            f = r.get_frame(i, with_jpeg=False)
            native.append(f.device_timestamp)
        out = {"file": os.path.basename(path),
               "resolution": f"{r.width}x{r.height}",
               "session_clock": dt_stats(ts)}
        good = [(s, n) for s, n in zip(ts, native) if n != 0]
        if len(good) > 5:
            s_ns = [g[0] for g in good]
            n_ts = [g[1] for g in good]
            unit_name, ns_per_unit = infer_time_unit(s_ns, n_ts)
            out["device_ts_inferred_unit"] = unit_name
            if ns_per_unit:
                out["native_clock"] = drift_analysis(s_ns, n_ts, ns_per_unit)
        return out, ts


def analyze_audio(path):
    with XrealAudioReader(path) as r:
        r.index_chunks()
        ts = r.timestamps
        out = {"file": os.path.basename(path),
               "nominal_rate_hz": r.sample_rate,
               "session_clock": dt_stats(ts)}
        # true hardware sample rate: cumulative samples vs session clock
        if r.chunk_count > 10:
            cum, cum_samples = [], 0
            for i in range(r.chunk_count):
                c = r.get_chunk(i)
                cum.append((c.timestamp_ns, cum_samples))
                cum_samples += c.num_samples
            fit = linfit([x[0] for x in cum], [x[1] for x in cum])
            if fit:
                measured = fit[0] * 1e9  # samples per second
                out["measured_rate_hz"] = round(measured, 2)
                out["audio_clock_drift_ppm"] = round(
                    (measured / r.sample_rate - 1.0) * 1e6, 1)
        return out, ts


# -------------------------------------------------------------- cross-stream

def cross_stream(streams):
    """Overlap window and coverage across all streams' session-clock spans."""
    spans = {k: (ts[0], ts[-1]) for k, ts in streams.items() if len(ts) >= 2}
    if len(spans) < 2:
        return None
    start = max(s[0] for s in spans.values())
    end = min(s[1] for s in spans.values())
    overlap_s = max(0.0, (end - start) / 1e9)
    out = {"overlap_s": round(overlap_s, 3), "coverage": {}}
    for k, (s0, s1) in spans.items():
        span = (s1 - s0) / 1e9
        out["coverage"][k] = round(100.0 * overlap_s / span, 1) if span > 0 else 0.0
    # NN tolerance suggestion: half the median dt of the sparsest stream
    sparsest = None
    for k, ts in streams.items():
        st = dt_stats(ts)
        if st and (sparsest is None or st["dt_ms"]["median"] > sparsest[1]):
            sparsest = (k, st["dt_ms"]["median"])
    if sparsest:
        out["suggested_nn_tolerance_ms"] = round(max(sparsest[1] * 1.5, 5.0), 1)
        out["sparsest_stream"] = sparsest[0]
    return out


# --------------------------------------------------------------------- main

def find_one(session_dir, pattern):
    hits = sorted(glob.glob(os.path.join(session_dir, pattern)))
    return hits[0] if hits else None


def run(args):
    files = {}
    if args.session:
        files = {
            "headpose": find_one(args.session, "headpose_*.bin"),
            "glasses_imu": find_one(args.session, "glasses_imu_*.bin"),
            "phone_imu": find_one(args.session, "phone_imu_*.bin"),
            "rgb": find_one(args.session, "rgbpose_*.bin"),
            "audio": find_one(args.session, "audio_*.bin"),
            "sync": find_one(args.session, "sync_*.txt"),
        }
    for k in ("headpose", "glasses_imu", "phone_imu", "rgb", "audio", "sync"):
        if getattr(args, k, None):
            files[k] = getattr(args, k)

    report, streams = {}, {}

    analyzers = {
        "headpose": analyze_headpose,
        "glasses_imu": lambda p: analyze_imu(p, "glasses"),
        "phone_imu": lambda p: analyze_imu(p, "phone"),
        "rgb": analyze_rgb,
        "audio": analyze_audio,
    }
    for key, fn in analyzers.items():
        path = files.get(key)
        if path and os.path.exists(path):
            try:
                report[key], streams[key] = fn(path)
            except Exception as e:
                report[key] = {"error": str(e), "file": os.path.basename(path)}

    if files.get("sync") and os.path.exists(files["sync"]):
        s = SessionSync(files["sync"])
        report["sync"] = {"unix_start_ms": s.unix_start_ms,
                          "timestamp_ns_at_start": s.timestamp_ns_at_start}

    xs = cross_stream(streams)
    if xs:
        report["cross_stream"] = xs

    print(json.dumps(report, indent=2))
    if args.json:
        with open(args.json, "w") as f:
            json.dump(report, f, indent=2)
        print(f"\nwritten: {args.json}", file=sys.stderr)
    return report


def selftest():
    """Generate a synthetic session with known timing defects and verify the
    report detects them: a 500 ms gap in head pose, +50 ppm IMU clock drift,
    RGB device_ts in microseconds, audio clock at -100 ppm."""
    import tempfile
    import selftest as gen  # reuse generators where layouts are plain

    d = tempfile.mkdtemp(prefix="xreal_timing_selftest_")
    NS = 1_000_000

    # headpose @60Hz with one 500ms gap after sample 100
    p = os.path.join(d, "headpose_t.bin")
    with open(p, "wb") as f:
        f.write(b"HEADPOSE" + struct.pack("<i", 1))
        t = 0
        for i in range(600):
            t += 16_666_667 + (500 * NS if i == 100 else 0)
            f.write(struct.pack("<If q 3f 4f I f I", i, t / 1e9, t,
                                0, 1.6, 0, 0, 0, 0, 1, 3, 1.0, 0))

    # glasses imu @1kHz, native clock drifting +50ppm
    p2 = os.path.join(d, "glasses_imu_t.bin")
    with open(p2, "wb") as f:
        f.write(b"IMURAW\x00\x00" + struct.pack("<ii", 1, 0))
        for i in range(5000):
            t = i * NS
            native = int(9_000_000_000 + t * 1.00005)
            f.write(struct.pack("<If q 9f 3q 3B", i, t / 1e9, t,
                                0, -9.8, 0, 0, 0, 0, 25, -10, 40,
                                native, native, 0, 1, 1, 0))

    # rgb @15fps, device_ts in MICROSECONDS
    p3 = os.path.join(d, "rgbpose_t.bin")
    with open(p3, "wb") as f:
        f.write(b"RGBPOSE\x00" + struct.pack("<iiii", 10, 2048, 1512, 2))
        for i in range(150):
            t = i * 66_666_667
            f.write(struct.pack("<If q 3f 4f 4f q I", i, t / 1e9, t,
                                0, 1.6, 0, 0, 0, 0, 1, 0, 0, 0, 0,
                                int(t / 1000), len(gen.TINY_JPEG)))
            f.write(gen.TINY_JPEG)

    # audio: nominal 48000, chunks timed so measured rate is 47995.2 (-100ppm)
    p4 = os.path.join(d, "audio_t.bin")
    with open(p4, "wb") as f:
        f.write(b"MLAUDCAP" + struct.pack("<iiii", 1, 48000, 1, 16))
        for i in range(100):
            t = int(i * 4800 / 48000 * 1.0001 * 1e9)  # chunks arrive 100ppm slow
            f.write(struct.pack("<If q I", i, t / 1e9, t, 4800))
            f.write(b"\x00\x00" * 4800)

    class A: pass
    a = A()
    a.session = None; a.json = None
    a.headpose, a.glasses_imu, a.rgb, a.audio = p, p2, p3, p4
    a.phone_imu = a.sync = None
    rep = run(a)

    ok = True
    def check(name, cond):
        nonlocal ok
        print(f"  [{'OK ' if cond else 'FAIL'}] {name}", file=sys.stderr)
        ok = ok and cond

    print("\nselftest checks:", file=sys.stderr)
    check("headpose gap detected", rep["headpose"]["session_clock"]["gaps_over_3x_median"] == 1
          and 490 < rep["headpose"]["session_clock"]["largest_gap_ms"] < 530)
    check("imu drift ~ +50ppm", abs(rep["glasses_imu"]["native_clock"]["drift_ppm"] - 50) < 2)
    check("rgb unit inferred us", rep["rgb"]["device_ts_inferred_unit"] == "us")
    check("audio drift ~ -100ppm", abs(rep["audio"]["audio_clock_drift_ppm"] + 100) < 5)
    check("cross-stream overlap > 0", rep["cross_stream"]["overlap_s"] > 3)
    print("\nSELFTEST " + ("OK" if ok else "FAILED"), file=sys.stderr)
    return 0 if ok else 1


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--session", help="session folder (auto-discovers files)")
    ap.add_argument("--headpose"); ap.add_argument("--glasses-imu", dest="glasses_imu")
    ap.add_argument("--phone-imu", dest="phone_imu"); ap.add_argument("--rgb")
    ap.add_argument("--audio"); ap.add_argument("--sync")
    ap.add_argument("--json", help="also write the report to this JSON file")
    ap.add_argument("--selftest", action="store_true")
    args = ap.parse_args()

    if args.selftest:
        sys.exit(selftest())
    if not (args.session or any([args.headpose, args.glasses_imu, args.phone_imu,
                                 args.rgb, args.audio])):
        ap.print_help()
        sys.exit(1)
    run(args)
