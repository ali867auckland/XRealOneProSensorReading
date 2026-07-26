# XRealCapture — code layout & Unity setup

Replaces `COWORK_IMPORT_INSTRUCTIONS.md`. The original archive was written
against the pre-verification plan; this version reflects the confirmed One Pro
capability matrix (see `XREAL_PIPELINE_REFERENCE.md`): **no hand tracking, no
depth mesh, no image tracking, no ARCameraManager on this hardware.** RGB goes
through the XREAL SDK's `XREALRGBCameraTexture` instead.

## Repo layout

```
Assets/Scripts/Core/
    BinaryFileWriter.cs        shared little-endian writer + session clock
    CaptureManager.cs          lifecycle, permissions, sync file  (execution order -100)
Assets/Scripts/Consumers/
    HeadTrackingConsumer.cs    6DoF head pose — timeline driver          → headpose_*.bin
    RGBCameraConsumer.cs       XREAL Eye via XREALRGBCameraTexture, JPEG → rgbpose_*.bin
    GlassesImuConsumer.cs      glasses IMU TCP (unofficial), full rate   → glasses_imu_*.bin
    AudioCaptureConsumer.cs    mic capture (glasses mics if exposed)     → audio_*.bin
    PhoneImuConsumer.cs        phone IMU via native .so (OPTIONAL)       → phone_imu_*.bin
    GlassesMetadataConsumer.cs one-shot factory calibration fetch (TCP 52999)
                               → glasses_config_*.json + glasses_meta_*.txt
Assets/Plugins/Android/arm64-v8a/   (empty — target for the optional native .so)
native/                        phone-IMU C++ plugin build (CMake) — keep OUTSIDE Assets/
python_readers/                laptop-side readers for the formats above — keep OUTSIDE Assets/
_on_hold_no_hw_support/        Hand/DepthMesh/ImageTracking consumers (.cs.txt, unsupported on One Pro)
_optional_phase4/              MonocularDepthConsumer (.cs.txt, needs Sentis + frame-source rework)
```

Only files under `Assets/` are compiled by Unity: 2 core + 6 consumers = 8 scripts.

## Unity project setup (order matters)

1. Build target → Android.
2. Package Manager: install **XR Interaction Toolkit** (+ Starter Assets sample).
   Do NOT install XR Hands or AR Foundation for their features — nothing uses
   them on One Pro (AR Foundation is fine if the XREAL SDK pulls it as a dependency).
3. Import the **XREAL SDK 3.1.0 tarball** (`com.xreal.xr`): Package Manager → + →
   Add package from tarball.
4. Project Settings → XR Plug-in Management → **Android tab** → enable XREAL.
   XREAL settings: 6DoF tracking. Leave hand-tracking input OFF.
5. Scene (start from the XREAL sample scene if in doubt):
   - Delete the default Main Camera.
   - Add **XR Origin** with Main Camera under Camera Offset.
   - Add child GameObject **CaptureSystem** → attach: CaptureManager,
     HeadTrackingConsumer, RGBCameraConsumer, GlassesImuConsumer,
     AudioCaptureConsumer, GlassesMetadataConsumer. (PhoneImuConsumer only
     after building the .so — it's also safe to attach; it disables itself
     if the lib is missing.)
   - No ARMeshManager / ARTrackedImageManager / ARCameraManager anywhere.
6. Inspector wiring: HeadTrackingConsumer.fallbackCameraTransform → Main Camera
   (optional; auto-found). Nothing else needs wiring — RGB uses the SDK singleton.
7. Project Settings → Script Execution Order → CaptureManager = **-100**.
8. Player Settings: IL2CPP, ARM64 only, min API 29,
   **Internet Access = Require** (needed for the glasses IMU TCP socket).
9. Build APK → `adb install`.

## On-device checklist (first run)

1. Glasses firmware updated (6DoF-with-Eye requires latest); Eye attached.
2. Glasses developer menu: **ethernet ON** (for the IMU stream at 169.254.2.1:52998).
3. Grant CAMERA + RECORD_AUDIO when prompted (CaptureManager waits for the dialogs).
4. For the FIRST run only: also attach `Assets/Scripts/Diagnostics/RGBMetadataProbe.cs`
   to CaptureSystem — it reflection-dumps the RGB texture object to logcat to
   answer whether per-frame gain/exposure are reachable
   (`adb logcat -s Unity | grep RGBProbe`). Remove it for real sessions.
5. Record a short session, then check `adb logcat -s Unity` for:
   - `[RGBCamera] First frame: WxH` → tells you the actual Eye delivery resolution
   - `[Audio] Device: '...'` lines → tells you whether the glasses mics appear
   - `[GlassesIMU] Connected` → TCP stream is alive
   - any `Dropped N frames` warnings → lower `rgbCameraHz` or `jpegQuality`
6. Pull: `adb pull /storage/emulated/0/Android/data/<package>/files/ ./session_YYYYMMDD/`
7. Verify files parse: `python python_readers/xreal_headpose_reader.py <file>` etc.

## Known open items

- **Eye intrinsics**: no SDK API, but the FACTORY calibration fetched by
  GlassesMetadataConsumer (glasses_config_*.json → RGB_camera.device_1) should
  contain fc/cc/kc — verify on the first run with
  `python python_readers/xreal_glasses_config.py glasses_config_*.json`.
  Checkerboard calibration remains the fallback if the block is absent.
  (rgbpose intrinsics fields stay zeros either way — apply from the config.)
- **Head→Eye extrinsic**: the config's SLAM_camera block (if present with Eye
  attached) carries imu_p_cam/imu_q_cam; otherwise calibrate the fixed offset.
- **RGB CPU-readability**: RGBCameraConsumer tries direct texture reads and
  falls back to AsyncGPUReadback automatically; the logcat warning tells you
  which path is active.
- **Glasses IMU protocol is unofficial** — firmware updates may break it; the
  consumer reconnects and the rest of the pipeline is unaffected.
- **Timestamp units of `GetTimeStamp()`** (rgbpose `device_timestamp`) are
  undocumented — recorded raw; characterize against the preamble clock offline.
