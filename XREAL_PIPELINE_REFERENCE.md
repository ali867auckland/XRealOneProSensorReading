# XREAL One Pro Sensor Capture Pipeline — Project Reference

**Status: planning/setup phase.** This document is the corrected successor to `ML2_PIPELINE_REFERENCE.md`, updated after verifying every capability claim against the XREAL docs (July 2026). Capability facts below are sourced from docs.xreal.com unless noted.

## Overview

Port of the ML2 multi-sensor capture pipeline to **XREAL One Pro** glasses + **XREAL Eye** RGB camera module, with a Samsung Galaxy phone as the compute unit (glasses tether via USB-C; the phone runs the Unity app). Same goal: research-grade synchronized multi-sensor capture written to timestamped little-endian binary files on the phone, pulled via `adb`, visualized in Rerun. The HLTO BLE biosensor pipeline is unchanged from ML2.

Layers 3 and 4 (Python readers, Rerun visualizers) are reused from the ML2 project. Layers 1 and 2 are rebuilt: there is no public native SDK for the glasses' spatial data — everything official goes through the **XREAL SDK for Unity 3.1.0** (Unity XR plugin architecture; current release as of July 2026, published 2025-11-25). The Enterprise SDK exposes raw glasses data (grayscale cameras + IMU) outside Unity, but is not publicly available.

## Hardware capability matrix (VERIFIED — this constrains everything)

From the official device support matrix (docs.xreal.com/XREALDevices/Compatibility):

| Feature | One Series (+ Eye) | Air 2 Ultra (for reference) |
|---|---|---|
| Head tracking | **6DoF** (Eye required; 3DoF without) | 6DoF |
| RGB camera | **Yes** (Eye) | No |
| Hand tracking | **No** | Yes |
| Depth mesh | **No** | Yes |
| Image tracking | **No** | Yes |
| Plane tracking | **No** | Yes |
| Spatial anchors | **No** | Yes |
| Controller | 3DoF (phone) | 3DoF |

The SDK *implements* hand tracking (XR Hands, 26 joints), meshing (ARMeshManager, 10 semantic labels), image tracking, planes, and anchors — but all are gated to Air 2 Ultra, which has stereo grayscale SLAM cameras. One Pro's Eye is a single RGB camera; SDK 3.1.0's release notes confirm the only feature Eye unlocks on One series is 6DoF head tracking. **HandTrackingConsumer, DepthMeshConsumer, and ImageTrackingConsumer from the original port plan have no data source on this hardware and are removed from the build.** (Decision pending on software substitutes — see "Deferred / on hold" below.)

Not available on One Pro, confirmed: hardware ToF/depth, eye tracking (no eye cameras — "XREAL Eye" is a world-facing 12MP RGB module despite the name), raw grayscale SLAM camera access (Enterprise SDK only; and One Pro has no dedicated SLAM cams anyway).

## Active capture modules

| # | Stream | Source | Rate | Binary format | Reader |
|---|---|---|---|---|---|
| 1 | Head pose 6DoF | Unity XR plugin (XREAL loader) — timeline driver | Update() rate | `HEADPOSE` v1 (XREAL) | `python_readers/xreal_headpose_reader.py` |
| 2 | RGB camera | `XREALRGBCameraTexture` (SDK class), JPEG-compressed | 15 fps target (SDK delivery undocumented) | `RGBPOSE` v10 (JPEG) | `python_readers/xreal_rgb_reader.py` |
| 3 | Glasses IMU | Unofficial TCP `169.254.2.1:52998` | ~1 kHz (full rate written) | `IMURAW` v1 | `python_readers/xreal_imu_reader.py` |
| 4 | Audio | Glasses mics (4×) via Android audio input, or phone mic fallback | 48 kHz PCM mono | `MLAUDCAP` v1 | `python_readers/xreal_audio_reader.py` |
| 5 | HLTO biometrics | BLE advertisements, Python on laptop | ~1 Hz effective | `HLTODATA` (unchanged) | reuse ml2 |

Deferred:

| 6 | Phone IMU | Android Sensor API, native C++ `.so` (reused from ML2, plain Android NDK build) | 200 Hz | `IMURAW` v1 (same as glasses) | `python_readers/xreal_imu_reader.py` |
| 7 | Monocular depth | Unity Sentis + Depth Anything V2 Small, per-pixel relative depth from RGB (Phase 4) — **now the only depth source in the project, candidate for promotion** | TBD | `DEPTHEST` (new) | to write |

NOTE: the XREAL formats follow the same 8-byte-magic convention as ML2 but are
NOT byte-identical to the ML2 files (different versions/payloads) — dedicated
readers live in `python_readers/` and are verified by `python_readers/selftest.py`.

Deferred / on hold (no hardware support; decision pending after first successful capture session):

- Hand tracking — candidate substitute: **offline MediaPipe Hands on recorded RGB** (laptop post-processing; 21 joints, monocular 3D). No Unity consumer needed — it becomes a laptop-side tool writing `HANDTRK` v2.
- Depth mesh — no substitute beyond monocular depth (#7).
- Image tracking — dropped unless a use case emerges.

Deliberately excluded (unchanged decision): plane detection, spatial anchors (unsupported anyway), phone GPS, phone barometer, phone camera.

## Key API facts (verified)

**RGB camera access is NOT via ARCameraManager.** The documented path is XREAL's own class:

```csharp
// docs.xreal.com/Camera/Access RGB Camera
XREALRGBCameraTexture cam = new XREALRGBCameraTexture();
cam.OnRGBCameraUpdate += OnFrame;   // callback per frame
cam.StartCapture();
// per frame: GetYUVFormatTextures() → Y/U/V planes (YUV_420_888)
//            GetResolution(), GetTimeStamp()
```

- No intrinsics API is documented. Options: offline checkerboard calibration of the Eye (store intrinsics in the file header or a sidecar), or record without and calibrate later. The `RGBPOSE` v4 format has intrinsics fields — fill them from the offline calibration.
- Resolution/fps are not documented; `GetResolution()` reports at runtime. Community reverse-engineering of the raw Eye feed found 2048×1512 @ ~60 fps (H.265 over UVC), stills up to 12 MP — but what the SDK hands Unity may differ. Measure on first run.
- Per-frame RGB pose: there is no separate camera-pose stream. Use head pose at the RGB timestamp + a fixed head→Eye extrinsic (estimate or calibrate; the Eye mounts rigidly).
- Raw YUV at high res is on the order of 10+ GB/min — **JPEG compression before write is mandatory** for any real session.

**Glasses IMU (unofficial).** TCP interface on the glasses' USB link-local ethernet: `169.254.2.1:52998`, ~1000 Hz, binary protocol. Requires enabling ethernet in the glasses' developer menu. Confirmed by multiple community projects: SamiMitwalli/One-Pro-IMU-Retriever-Demo, Skarian/one-xr, GabiLegrand/xreal-imu-python. Frame headers `2836`/`2736` per one-xr. Unofficial — may break with glasses firmware updates; capture defensively (reconnect loop, log protocol errors, never let it stall other consumers).

**Head pose.** Standard Unity XR path (camera pose from the XR plugin). Extras worth logging cheaply: `NotTrackingReason` (SDK 3.1.0 added a `Scanning` value) as a status byte — `HEADPOSE` v3 already has status/confidence-style fields from ML2.

**Audio.** One Pro has 4 microphones. Whether they surface as the default Android audio input over USB-C is not documented — verify at runtime (enumerate input devices); fall back to phone mic. Unity `Microphone` API or AAudio either way; write `MLAUDCAP` format.

**Optional cheap extras (not yet planned):** phone-as-3DoF-controller pose (XRI input device) if controller motion is ever interesting. Nothing else exists in the SDK for One Pro — no occlusion/depth textures, point clouds, or light estimation on any device.

## Environment (verified)

- **Unity 2022.3 LTS**, 3D Built-In Render Pipeline template. Officially supported by SDK 3.1.0 (2021.3 / 2022.3 / 6000.0 LTS). Built-in RP works out of the box; URP has gotchas (not needed here).
- **XREAL SDK for Unity 3.1.0** (tarball import). Requires latest glasses firmware for 6DoF-with-Eye.
- **Phone compatibility is narrow — CHECK BEFORE ANYTHING ELSE.** Officially supported: Beam Pro, Galaxy S24 *Snapdragon* (SM-S9210 — China/HK variant; most non-US retail S24s incl. NZ are Exynos SM-S921B, which is NOT listed), Galaxy S25 (SM-S931U). SDK 3.1.0 was tested on Beam Pro + S25. Verify the phone's exact model number (Settings → About phone). **Do not upgrade the dev phone to Android 16** (XREAL compatibility warning, July 2026).
- Player Settings: IL2CPP, ARM64 only, min API 29, write permission External (same as ML2).
- Sentis (Phase 4 only): add by name `com.unity.sentis` on 2022.3 (`com.unity.ai.inference` on Unity 6). Caveat: Sentis 1.4+ docs state Unity 2023.2+ — pin a 1.x version whose docs match 2022.3, or revisit editor choice at Phase 4. Depth Anything V2 Small ONNX: huggingface.co/onnx-community/depth-anything-v2-small (community-proven pattern, not vendor-validated).

## Unity project setup (revised — XR Hands and AR Foundation feature setup removed)

1. New Unity 2022.3 project, 3D Built-In template ✅ (done — `XRealOneProSensorReading`)
2. Switch build target to Android.
3. Install **XR Interaction Toolkit** from Unity Registry (+ Starter Assets sample, for the XR Origin rig and phone-controller input). Skip XR Hands and Hands Interaction Demo (no hand tracking on this hardware). AR Foundation only if the XREAL SDK declares it as a dependency — it provides nothing usable on One Pro.
4. Import the XREAL SDK 3.1.0 tarball (Package Manager → Add package from tarball).
5. Project Settings → XR Plug-in Management → Android tab → enable XREAL. SDK settings: 6DoF tracking. (Hands input option: leave off.)
6. Scene: delete default Main Camera; add **XR Origin** with Main Camera under Camera Offset. No ARMeshManager, no ARTrackedImageManager, no ARCameraManager. Follow the XREAL Getting Started sample scene as the reference for required components (XR Origin + SDK session components).
7. Create `CaptureSystem` child GameObject: **CaptureManager** + consumers: `HeadPoseConsumer`, `RGBCameraConsumer` (wraps XREALRGBCameraTexture), `GlassesImuConsumer` (TCP client on a background thread), `AudioConsumer`. (`PhoneImuConsumer` when the native `.so` is rebuilt; `MonocularDepthConsumer` at Phase 4.)
8. Script Execution Order: CaptureManager at −100.
9. Player Settings as above → Build APK → `adb install`.
10. Enable ethernet in the glasses developer menu (for the IMU TCP stream). Connect glasses, launch via ControlGlasses, record.
11. `adb pull /storage/emulated/0/Android/data/<package>/files/ ./session_YYYYMMDD/` → `organize_sessions.py` → `match_hlto_sessions.py` → Rerun.

## Synchronization

Same software model as ML2 (no hardware trigger): device monotonic ns timestamps per sample; `SyncTimeStamp.cs` writes wall-clock unix ms at recording start; laptop-side reconciliation onto a unix-ms axis; nearest-neighbour cross-stream matching.

Changes from ML2:

- **Timeline driver**: head pose (there is no depth stream). Alternative: RGB, as the slowest continuous stream — decide when tuning the visualizer.
- **Three clock domains now**: (a) Unity/XR timestamps on the phone, (b) glasses IMU timestamps from the TCP protocol (protocol-defined — check whether they share the phone clock; if not, sync via arrival time + offset estimation), (c) laptop unix clock (HLTO). Verify empirically in session one.
- Timezone gotcha from ML2 (UTC vs NZT filenames) still applies.

## Binary formats

Convention unchanged (8-byte magic + int32 version + config, then per-sample: frame u32 + unityTime f32 + timestampNs i64 + payload; all little-endian).

XREAL formats (readers in `python_readers/`, layouts documented in each consumer's header comment): `HEADPOSE` v1 (60-byte samples), `RGBPOSE` v10 (JPEG payload + head pose + device timestamp), `IMURAW` v1 (79-byte samples; glasses and phone IMU share the layout, different clock domains in the ts fields), `MLAUDCAP` v1 (chunked 16-bit PCM). `HLTODATA` unchanged (ML2 reader works).

Clock model (three domains): (1) session stopwatch clock — every per-sample preamble `timestamp_ns`; anchored to unix wall-clock by the `unix_start_ms` + `timestamp_ns_at_start` pair in `sync_*.txt` (captured at the same instant in CaptureManager.StartRecording) — use this for ALL cross-stream sync; (2) sensor-native clocks (glasses device ns, Android boottime ns, XREAL RGB `GetTimeStamp()`) — extra per-sample fields, intra-stream analysis only; (3) laptop unix clock (HLTO), aligned via `sync_*.txt` as on ML2.

Still to write: `DEPTHEST` reader (monocular depth, Phase 4). `DEPTHMSH`, `HANDTRK` v2, `IMGTRACK` are **on hold** with their consumers (in `_on_hold_no_hw_support/`); `HANDTRK` v2 revives if the MediaPipe substitute is adopted (written by the laptop tool, not the headset app).

## Reused unchanged from ML2

HLTO capture (`hlto_advert_capture.py`) and its reader, `organize_sessions.py`, `match_hlto_sessions.py`, `ml2_labeller.py`, coordinate transform helpers (Unity left-handed Y-up → CV right-handed conversion applies identically — XREAL uses Unity conventions). The Rerun visualizers are reusable in structure (dynamic blueprint, timestamp matching) but need their loaders pointed at the new `python_readers/xreal_*` classes instead of the `ml2_*` ones.

## Risk register

1. **Phone variant** — Exynos S24 not officially supported. Verify model number first. (Highest risk, cheapest to check.)
2. **Glasses firmware** — 6DoF-with-Eye needs latest firmware; update via the official app before session one.
3. **IMU TCP interface is unofficial** — may change/break with firmware updates; no support recourse.
4. **RGB unknowns** — actual resolution/fps from the SDK, intrinsics (none provided), JPEG encode cost on-device at capture rate.
5. **Audio routing** — glasses mics as Android input is unverified.
6. **Sentis on 2022.3** — version pinning uncertainty (Phase 4 only).
7. **Android 16** — do not upgrade the phone.

## Sources

docs.xreal.com: XREALDevices/Compatibility · Getting Started with XREAL SDK · Release Note/XREAL SDK 3.1.0 · Camera/Access RGB Camera · Depth Mesh, Hand Tracking, Image Tracking, Plane Detection, Spatial Anchor pages (feature docs; Air 2 Ultra-gated) · XREALDevices/XREAL Glasses. developer.xreal.com/download. github.com: SamiMitwalli/One-Pro-IMU-Retriever-Demo, Skarian/one-xr, GabiLegrand/xreal-imu-python, Aloim/Xreal-One-Pro-Eye-RGB-Camera-feed-on-Android. huggingface.co/onnx-community/depth-anything-v2-small.
