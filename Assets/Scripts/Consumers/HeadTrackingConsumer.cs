using UnityEngine;
using UnityEngine.XR;

/// <summary>
/// Captures 6DoF head tracking pose from the XREAL XR plugin via Unity XR input.
/// This is the TIMELINE DRIVER — all other sensors sync to head tracking timestamps.
///
/// RATE: Polls per Unity Update(). The X1 chip tracks internally at sub-3ms latency;
///       effective capture rate = min(headTrackingHz, app frame rate).
///
/// Binary format "HEADPOSE" version 1 (XREAL layout — see python_readers/xreal_headpose_reader.py):
///   Header: "HEADPOSE" (8 bytes) + version (int32) = 1
///   Per-sample (60 bytes):
///     frame_index    (uint32)
///     unity_time     (float32) — Time.time
///     timestamp_ns   (int64)   — session stopwatch clock (see BinaryFileWriter.GetTimestampNs)
///     pos_x/y/z      (float32 × 3) — world position (Unity left-handed, Y-up)
///     rot_x/y/z/w    (float32 × 4) — world rotation quaternion
///     tracking_state (uint32)  — UnityEngine.XR.InputTrackingState bitmask
///                                 (bit0 = Position, bit1 = Rotation; both set = 6DoF valid)
///     confidence     (float32) — always 1.0 (XREAL SDK exposes no confidence)
///     error_flags    (uint32)  — reserved, 0
/// </summary>
public class HeadTrackingConsumer : MonoBehaviour
{
    [Header("Fallback")]
    [Tooltip("Optional: Main Camera transform, used if the XR head device is not available")]
    public Transform fallbackCameraTransform;

    private BinaryFileWriter _writer;
    private uint _frameIndex;
    private float _nextCaptureTime;
    private float _captureInterval;

    private const int FORMAT_VERSION = 1;

    private void Start()
    {
        _captureInterval = 1f / CaptureManager.Instance.headTrackingHz;
        if (fallbackCameraTransform == null && Camera.main != null)
            fallbackCameraTransform = Camera.main.transform;
    }

    public void OnRecordingStarted()
    {
        _writer = new BinaryFileWriter("headpose", flushInterval: 180);
        _frameIndex = 0;
        _nextCaptureTime = 0f;

        _writer.WriteMagic("HEADPOSE");
        _writer.WriteInt32(FORMAT_VERSION);

        Debug.Log("[HeadTracking] Recording started");
    }

    public void OnRecordingStopped()
    {
        _writer?.Dispose();
        _writer = null;
        Debug.Log("[HeadTracking] Recording stopped");
    }

    public void OnFlushRequested()
    {
        _writer?.Flush();
    }

    private void Update()
    {
        if (_writer == null || !_writer.IsOpen) return;
        if (!CaptureManager.Instance.isRecording) return;
        if (Time.time < _nextCaptureTime) return;

        _nextCaptureTime = Time.time + _captureInterval;

        Vector3 position;
        Quaternion rotation;
        InputTrackingState trackingState = InputTrackingState.None;

        var headDevice = InputDevices.GetDeviceAtXRNode(XRNode.Head);
        if (headDevice.isValid)
        {
            headDevice.TryGetFeatureValue(CommonUsages.devicePosition, out position);
            headDevice.TryGetFeatureValue(CommonUsages.deviceRotation, out rotation);
            headDevice.TryGetFeatureValue(CommonUsages.trackingState, out trackingState);
        }
        else if (fallbackCameraTransform != null)
        {
            // Camera transform is driven by the XR plugin — same pose, no state info.
            position = fallbackCameraTransform.position;
            rotation = fallbackCameraTransform.rotation;
            trackingState = InputTrackingState.Position | InputTrackingState.Rotation;
        }
        else
        {
            return; // nothing to record
        }

        long timestampNs = BinaryFileWriter.GetTimestampNs();

        _writer.WriteSamplePreamble(_frameIndex, Time.time, timestampNs);
        _writer.WriteVector3(position);
        _writer.WriteQuaternion(rotation);
        _writer.WriteUInt32((uint)trackingState);
        _writer.WriteFloat(1.0f);  // confidence (not exposed by XREAL SDK)
        _writer.WriteUInt32(0);    // error_flags (reserved)

        _writer.ConditionalFlush();
        _frameIndex++;
    }
}
