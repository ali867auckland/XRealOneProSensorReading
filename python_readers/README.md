# XREAL capture — Python readers

Readers for the binary formats written by the XRealCapture Unity consumers.
Same interface style as the ML2 readers (context manager, `index_*()`,
`timestamps`, `find_*_by_timestamp()`), but these formats are **XREAL-specific
versions** — they are NOT byte-identical to the ML2 files, so use these readers
for XREAL sessions and the `ml2_*` readers for ML2 sessions.

| File | Reads | Written by |
|---|---|---|
| `xreal_headpose_reader.py` | `headpose_*.bin` (HEADPOSE v1) | HeadTrackingConsumer |
| `xreal_imu_reader.py` | `glasses_imu_*.bin` and `phone_imu_*.bin` (IMURAW v1) | GlassesImuConsumer / PhoneImuConsumer |
| `xreal_rgb_reader.py` | `rgbpose_*.bin` (RGBPOSE v10, JPEG payload) | RGBCameraConsumer |
| `xreal_audio_reader.py` | `audio_*.bin` (MLAUDCAP v1) — has `to_wav()` | AudioCaptureConsumer |
| `xreal_sync.py` | `sync_*.txt` — session clock → unix ms mapping | CaptureManager |
| `xreal_glasses_config.py` | `glasses_config_*.json` — factory calibration: **RGB intrinsics**, IMU bias model, IMU→cam extrinsic | GlassesMetadataConsumer |
| `timing_report.py` | per-session timing health report (rates, jitter, gaps, clock drift, RGB unit inference, overlap) | — |
| `selftest.py` | generates synthetic files and round-trips all readers | — |

## Quick start

```bash
python selftest.py                             # verify the readers themselves
python timing_report.py --selftest             # verify the timing analyzer
python timing_report.py --session ./session_20260725/   # run on a pulled session
python xreal_headpose_reader.py headpose_20260725_143000.bin
python xreal_imu_reader.py glasses_imu_20260725_143000.bin
python xreal_rgb_reader.py rgbpose_20260725_143000.bin
python xreal_audio_reader.py audio_20260725_143000.bin out.wav
```

## Clock model (three domains — read this before syncing anything)

1. **Session stopwatch clock** — every stream's per-sample preamble
   `timestamp_ns`. Use THIS for all cross-stream alignment. Map to wall clock
   with `SessionSync.to_unix_ms()` (anchor pair in `sync_*.txt`).
2. **Sensor-native clocks** — extra fields: glasses device clock (ns) in
   `glasses_imu` `accel_ts/gyro_ts/mag_ts` and `rgbpose` `device_timestamp`;
   Android boottime (ns) in `phone_imu`. Use for intra-stream jitter/rate
   analysis only.
3. **Laptop unix clock** — HLTO recording; aligned via `sync_*.txt` exactly as
   in the ML2 pipeline.

## Glasses IMU axes

`glasses_imu` values are recorded in the TCP wire frame with no axis remap
(gyro rad/s, accel m/s²). Community drivers disagree about the "right" target
frame, so the remap decision is deferred to analysis — see the header of
`GlassesImuConsumer.cs` for the wire-frame details and options.

## RGB notes

Frames are JPEG; `RgbFrame.decode()` needs `opencv-python` (or `pillow`).
The stored pose is the HEAD pose at capture — apply your offline-calibrated
head→Eye extrinsic. Intrinsics fields are zeros until the Eye is calibrated
(checkerboard); keep the calibration result alongside the session.
