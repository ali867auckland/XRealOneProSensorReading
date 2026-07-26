using System;
using System.Runtime.InteropServices;
using UnityEngine;

/// <summary>
/// P/Invoke bridge for the phone's IMU via the Android Sensor API.
/// Links to libxreal_native_capture.so (built from native/src/mlimu.cpp, reused from ML2).
///
/// OPTIONAL MODULE: requires the native .so in Assets/Plugins/Android/arm64-v8a/.
/// Safe to leave in the project — it catches DllNotFoundException and disables itself.
/// </summary>
public static class PhoneImuNative
{
    private const string LIB_NAME = "xreal_native_capture";

    [StructLayout(LayoutKind.Sequential)]
    public struct ImuData
    {
        public float accelX, accelY, accelZ;
        public long accelTimestamp;
        public byte accelValid;

        public float gyroX, gyroY, gyroZ;
        public long gyroTimestamp;
        public byte gyroValid;

        public float magX, magY, magZ;
        public long magTimestamp;
        public byte magValid;
    }

    [DllImport(LIB_NAME)]
    public static extern int ImuNative_Init(int targetRateHz);

    [DllImport(LIB_NAME)]
    public static extern int ImuNative_GetLatest(ref ImuData data);

    [DllImport(LIB_NAME)]
    public static extern void ImuNative_Shutdown();
}

/// <summary>
/// Polls the phone's IMU via the native plugin and writes to binary.
///
/// RATE: device-dependent (S24-class ≈ up to ~500 Hz accel/gyro, ~100 Hz mag).
///       200 Hz default. Duplicate sensor samples (unchanged native timestamps)
///       are skipped, so the file rate reflects the true sensor rate.
///
/// Binary format "IMURAW" version 1 — identical layout to glasses_imu (see
/// python_readers/xreal_imu_reader.py). Note the per-sample accel/gyro/mag
/// timestamps here are the ANDROID sensor clock (CLOCK_BOOTTIME ns) — a third
/// clock domain, distinct from both the session stopwatch clock (preamble) and
/// the glasses device clock. Use the preamble timestamp for cross-stream sync.
/// </summary>
public class PhoneImuConsumer : MonoBehaviour
{
    [Header("Settings")]
    public int targetRateHz = 200;

    private BinaryFileWriter _writer;
    private uint _frameIndex;
    private float _nextCaptureTime;
    private float _captureInterval;
    private bool _nativeInitialized;
    private long _lastAccelTs;

    private PhoneImuNative.ImuData _data;

    private const int FORMAT_VERSION = 1;

    private void Start()
    {
        _captureInterval = 1f / targetRateHz;
    }

    public void OnRecordingStarted()
    {
        try
        {
            int result = PhoneImuNative.ImuNative_Init(targetRateHz);
            if (result != 0)
            {
                Debug.LogError($"[PhoneIMU] Native init failed: {result}");
                return;
            }
            _nativeInitialized = true;
        }
        catch (DllNotFoundException)
        {
            Debug.LogWarning("[PhoneIMU] Native library not found — build native/ to enable phone IMU. Skipping.");
            return;
        }

        _writer = new BinaryFileWriter("phone_imu", flushInterval: 500);
        _frameIndex = 0;
        _nextCaptureTime = 0f;
        _lastAccelTs = 0;

        _writer.WriteMagic("IMURAW");
        _writer.WriteInt32(FORMAT_VERSION);
        _writer.WriteInt32(targetRateHz);

        Debug.Log("[PhoneIMU] Recording started");
    }

    public void OnRecordingStopped()
    {
        if (_nativeInitialized)
        {
            PhoneImuNative.ImuNative_Shutdown();
            _nativeInitialized = false;
        }

        _writer?.Dispose();
        _writer = null;
        Debug.Log("[PhoneIMU] Recording stopped");
    }

    public void OnFlushRequested()
    {
        _writer?.Flush();
    }

    private void Update()
    {
        if (_writer == null || !_writer.IsOpen) return;
        if (!_nativeInitialized) return;
        if (!CaptureManager.Instance.isRecording) return;
        if (Time.time < _nextCaptureTime) return;

        _nextCaptureTime = Time.time + _captureInterval;

        _data = new PhoneImuNative.ImuData();
        int result = PhoneImuNative.ImuNative_GetLatest(ref _data);
        if (result != 0) return;

        // Skip duplicates — the native side returns the latest sample, which may
        // not have changed since the previous poll.
        if (_data.accelTimestamp != 0 && _data.accelTimestamp == _lastAccelTs) return;
        _lastAccelTs = _data.accelTimestamp;

        long timestampNs = BinaryFileWriter.GetTimestampNs();
        _writer.WriteSamplePreamble(_frameIndex, Time.time, timestampNs);

        _writer.WriteFloat(_data.accelX);
        _writer.WriteFloat(_data.accelY);
        _writer.WriteFloat(_data.accelZ);

        _writer.WriteFloat(_data.gyroX);
        _writer.WriteFloat(_data.gyroY);
        _writer.WriteFloat(_data.gyroZ);

        _writer.WriteFloat(_data.magX);
        _writer.WriteFloat(_data.magY);
        _writer.WriteFloat(_data.magZ);

        _writer.WriteInt64(_data.accelTimestamp);
        _writer.WriteInt64(_data.gyroTimestamp);
        _writer.WriteInt64(_data.magTimestamp);

        _writer.WriteByte(_data.accelValid);
        _writer.WriteByte(_data.gyroValid);
        _writer.WriteByte(_data.magValid);

        _writer.ConditionalFlush();
        _frameIndex++;
    }
}
