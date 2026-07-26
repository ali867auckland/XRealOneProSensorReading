using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Unity.XR.XREAL;

/// <summary>
/// Captures RGB camera frames from the XREAL Eye via the XREAL SDK's
/// XREALRGBCameraTexture (namespace Unity.XR.XREAL). NOTE: on One Pro the
/// AR Foundation ARCameraManager path does NOT exist — this class is the
/// documented RGB access route (docs.xreal.com → Camera → Access RGB Camera).
///
/// PIPELINE:
///   OnRGBCameraUpdate → Update() grabs the 3 YUV_420_888 plane textures →
///   plane bytes acquired (CPU read if the textures are readable, otherwise
///   AsyncGPUReadback) → background worker converts YUV→RGB24, JPEG-encodes,
///   and writes the file. Raw RGB at Eye resolution is >10 GB/min — JPEG is
///   mandatory for real sessions.
///
/// RATE: actual sensor delivery rate/resolution is UNDOCUMENTED (GetResolution()
///       reports at runtime; community measurements suggest 2048×1512 up to 60fps).
///       Capture is throttled to CaptureManager.rgbCameraHz (default 15).
///
/// INTRINSICS: the XREAL SDK exposes NO intrinsics API. The header/frames carry
///       zeros — calibrate the Eye offline (checkerboard) and store fx,fy,cx,cy
///       in the session notes, or update this consumer if a future SDK adds them.
///
/// Binary format "RGBPOSE" version 10 (XREAL JPEG layout — see python_readers/xreal_rgb_reader.py):
///   Header: "RGBPOSE\0" (8) + version (int32) = 10 + width (int32) + height (int32)
///           + format (int32) = 2 (2 = JPEG)
///   Per-frame:
///     frame_index (uint32) + unity_time (float32) + timestamp_ns (int64)
///     pose: pos(3f) + rot(4f)                  — head pose at capture (Eye is head-rigid;
///                                                apply your calibrated head→Eye extrinsic offline)
///     intrinsics: fx, fy, cx, cy (4f)          — zeros until offline calibration
///     device_timestamp (int64)                 — XREALRGBCameraTexture.GetTimeStamp()
///                                                (glasses clock domain, units undocumented — recorded raw)
///     data_size (uint32) + jpeg_bytes (byte[data_size])
/// </summary>
public class RGBCameraConsumer : MonoBehaviour
{
    [Header("Settings")]
    [Range(1, 100)]
    public int jpegQuality = 75;

    [Tooltip("Max frames queued for encoding before frames are dropped (backpressure).")]
    public int maxQueuedFrames = 3;

    private BinaryFileWriter _writer;      // owned by the worker thread after start
    private uint _frameIndex;
    private float _nextCaptureTime;
    private float _captureInterval;

    private XREALRGBCameraTexture _cameraTexture;
    private volatile bool _frameAvailable;
    private ulong _lastDeviceTimestamp;

    private bool _cpuReadable = true;      // optimistic; falls back to GPU readback on first failure
    private bool _capturing;

    // --- worker ---
    private Thread _workerThread;
    private readonly ConcurrentQueue<FrameJob> _jobQueue = new ConcurrentQueue<FrameJob>();
    private readonly ConcurrentQueue<byte[][]> _bufferPool = new ConcurrentQueue<byte[][]>();
    private readonly AutoResetEvent _jobSignal = new AutoResetEvent(false);
    private volatile bool _workerRunning;
    private volatile bool _flushRequested;
    private int _droppedFrames;

    private const int FORMAT_VERSION = 10;
    private const int FORMAT_JPEG = 2;

    private class FrameJob
    {
        public byte[][] planes;            // [y, u, v]
        public int yW, yH, uW, uH, vW, vH;
        public Vector3 position;
        public Quaternion rotation;
        public float unityTime;
        public long timestampNs;
        public long deviceTimestamp;
        public uint frameIndex;
    }

    private void Start()
    {
        _captureInterval = 1f / CaptureManager.Instance.rgbCameraHz;
    }

    public void OnRecordingStarted()
    {
        _frameIndex = 0;
        _nextCaptureTime = 0f;
        _lastDeviceTimestamp = 0;
        _droppedFrames = 0;

        try
        {
            _cameraTexture = XREALRGBCameraTexture.CreateSingleton();
            _cameraTexture.OnRGBCameraUpdate += OnFrameArrived;
            _cameraTexture.StartCapture();
            _capturing = true;
        }
        catch (Exception e)
        {
            Debug.LogError($"[RGBCamera] Failed to start XREAL RGB capture: {e.Message} " +
                           "(is the Eye attached, and is this running on the glasses?)");
            _capturing = false;
            return;
        }

        _workerRunning = true;
        _workerThread = new Thread(WorkerLoop) { IsBackground = true, Name = "RGBEncoder" };
        _workerThread.Start();

        Debug.Log("[RGBCamera] Recording started (writer deferred to first frame)");
    }

    public void OnRecordingStopped()
    {
        if (_capturing)
        {
            try
            {
                _cameraTexture.OnRGBCameraUpdate -= OnFrameArrived;
                _cameraTexture.StopCapture();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[RGBCamera] StopCapture: {e.Message}");
            }
            _capturing = false;
        }

        // Let the worker drain the queue, then exit and close the file.
        _workerRunning = false;
        _jobSignal.Set();
        if (_workerThread != null && !_workerThread.Join(5000))
            Debug.LogWarning("[RGBCamera] Worker did not exit in 5s");
        _workerThread = null;

        if (_droppedFrames > 0)
            Debug.LogWarning($"[RGBCamera] Dropped {_droppedFrames} frames (encoder backpressure)");
        Debug.Log("[RGBCamera] Recording stopped");
    }

    public void OnFlushRequested()
    {
        _flushRequested = true;
        _jobSignal.Set();
    }

    private void OnFrameArrived()
    {
        // Callback thread is undocumented — only set a flag; all texture access
        // happens on the main thread in Update().
        _frameAvailable = true;
    }

    private void Update()
    {
        if (!_capturing || !_workerRunning) return;
        if (!CaptureManager.Instance.isRecording) return;
        if (!_frameAvailable) return;
        if (Time.time < _nextCaptureTime) return;

        var textures = _cameraTexture.GetYUVFormatTextures();
        if (textures == null || textures.Length < 3 || textures[0] == null) return;

        ulong deviceTs = _cameraTexture.GetTimeStamp();
        if (deviceTs != 0 && deviceTs == _lastDeviceTimestamp) return; // same frame
        _lastDeviceTimestamp = deviceTs;
        _frameAvailable = false;
        _nextCaptureTime = Time.time + _captureInterval;

        if (_jobQueue.Count >= maxQueuedFrames)
        {
            _droppedFrames++;
            return;
        }

        var job = new FrameJob
        {
            yW = textures[0].width, yH = textures[0].height,
            uW = textures[1] != null ? textures[1].width : 0,
            uH = textures[1] != null ? textures[1].height : 0,
            vW = textures[2] != null ? textures[2].width : 0,
            vH = textures[2] != null ? textures[2].height : 0,
            unityTime = Time.time,
            timestampNs = BinaryFileWriter.GetTimestampNs(),
            deviceTimestamp = unchecked((long)deviceTs),
            frameIndex = _frameIndex,
        };

        // Head pose at capture time (Eye is rigidly mounted to the glasses).
        var head = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.Head);
        head.TryGetFeatureValue(UnityEngine.XR.CommonUsages.devicePosition, out job.position);
        head.TryGetFeatureValue(UnityEngine.XR.CommonUsages.deviceRotation, out job.rotation);

        job.planes = RentBuffers(job);
        if (job.planes == null) return;

        if (_cpuReadable)
        {
            try
            {
                CopyPlaneCpu(textures[0], job.planes[0]);
                if (textures[1] != null) CopyPlaneCpu(textures[1], job.planes[1]);
                if (textures[2] != null) CopyPlaneCpu(textures[2], job.planes[2]);
                EnqueueJob(job);
                return;
            }
            catch (UnityException)
            {
                Debug.LogWarning("[RGBCamera] YUV textures are not CPU-readable — switching to AsyncGPUReadback");
                _cpuReadable = false;
            }
        }

        // GPU readback path (textures not CPU-readable)
        RequestGpuReadback(textures, job);
    }

    private static void CopyPlaneCpu(Texture2D tex, byte[] dst)
    {
        var native = tex.GetRawTextureData<byte>();
        int count = Mathf.Min(native.Length, dst.Length);
        Unity.Collections.NativeArray<byte>.Copy(native, 0, dst, 0, count);
    }

    private void RequestGpuReadback(Texture2D[] textures, FrameJob job)
    {
        int pending = 0;
        bool failed = false;

        for (int p = 0; p < 3; p++)
        {
            if (textures[p] == null) continue;
            int planeIdx = p;
            pending++;
            AsyncGPUReadback.Request(textures[p], 0, request =>
            {
                if (request.hasError) { failed = true; }
                else
                {
                    var data = request.GetData<byte>();
                    int count = Mathf.Min(data.Length, job.planes[planeIdx].Length);
                    Unity.Collections.NativeArray<byte>.Copy(data, 0, job.planes[planeIdx], 0, count);
                }

                if (Interlocked.Decrement(ref pending) == 0)
                {
                    if (failed) { _bufferPool.Enqueue(job.planes); _droppedFrames++; }
                    else EnqueueJob(job);
                }
            });
        }

        if (pending == 0) _bufferPool.Enqueue(job.planes);
    }

    private byte[][] RentBuffers(FrameJob job)
    {
        int ySize = job.yW * job.yH;
        int uSize = job.uW * job.uH;
        int vSize = job.vW * job.vH;

        if (_bufferPool.TryDequeue(out var buffers)
            && buffers[0].Length == ySize && buffers[1].Length == uSize && buffers[2].Length == vSize)
            return buffers;

        return new[] { new byte[ySize], new byte[uSize], new byte[vSize] };
    }

    private void EnqueueJob(FrameJob job)
    {
        _frameIndex++;
        _jobQueue.Enqueue(job);
        _jobSignal.Set();
    }

    // ------------------------------------------------------------------ worker

    private void WorkerLoop()
    {
        byte[] rgbBuffer = null;

        try
        {
            while (_workerRunning || !_jobQueue.IsEmpty)
            {
                if (_jobQueue.TryDequeue(out var job))
                {
                    ProcessJob(job, ref rgbBuffer);
                    _bufferPool.Enqueue(job.planes);
                }
                else
                {
                    if (_flushRequested) { _flushRequested = false; _writer?.Flush(); }
                    _jobSignal.WaitOne(100);
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[RGBCamera] Worker error: {e}");
        }
        finally
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private void ProcessJob(FrameJob job, ref byte[] rgbBuffer)
    {
        if (_writer == null)
        {
            _writer = new BinaryFileWriter("rgbpose", flushInterval: 60);
            _writer.WriteMagic("RGBPOSE");
            _writer.WriteInt32(FORMAT_VERSION);
            _writer.WriteInt32(job.yW);
            _writer.WriteInt32(job.yH);
            _writer.WriteInt32(FORMAT_JPEG);
            Debug.Log($"[RGBCamera] First frame: {job.yW}×{job.yH}");
        }

        int rgbSize = job.yW * job.yH * 3;
        if (rgbBuffer == null || rgbBuffer.Length != rgbSize)
            rgbBuffer = new byte[rgbSize];

        Yuv420ToRgb24(job.planes[0], job.planes[1], job.planes[2],
                      job.yW, job.yH, job.uW, job.uH, rgbBuffer);

        // ImageConversion.EncodeArrayToJPG is documented thread-safe (added for
        // use with AsyncGPUReadback worker patterns).
        byte[] jpeg = ImageConversion.EncodeArrayToJPG(
            rgbBuffer, GraphicsFormat.R8G8B8_UNorm,
            (uint)job.yW, (uint)job.yH, (uint)(job.yW * 3), jpegQuality);

        if (jpeg == null || jpeg.Length == 0) return;

        _writer.WriteSamplePreamble(job.frameIndex, job.unityTime, job.timestampNs);
        _writer.WriteVector3(job.position);
        _writer.WriteQuaternion(job.rotation);
        _writer.WriteFloat(0f); // fx — no intrinsics API; calibrate offline
        _writer.WriteFloat(0f); // fy
        _writer.WriteFloat(0f); // cx
        _writer.WriteFloat(0f); // cy
        _writer.WriteInt64(job.deviceTimestamp);
        _writer.WriteUInt32((uint)jpeg.Length);
        _writer.WriteBytes(jpeg);
        _writer.ConditionalFlush();
    }

    /// <summary>
    /// Planar YUV 4:2:0 (I420-style: full-res Y, half-res U and V planes) → RGB24.
    /// BT.601 limited-range coefficients (standard for Android camera YUV_420_888).
    /// </summary>
    private static void Yuv420ToRgb24(byte[] y, byte[] u, byte[] v,
                                      int yW, int yH, int uW, int uH, byte[] rgb)
    {
        bool hasChroma = u.Length > 0 && v.Length > 0 && uW > 0;

        for (int row = 0; row < yH; row++)
        {
            int yRow = row * yW;
            int uvRow = hasChroma ? Mathf.Min(row >> 1, uH - 1) * uW : 0;
            int outIdx = yRow * 3;

            for (int col = 0; col < yW; col++)
            {
                int c = y[yRow + col] - 16;
                if (c < 0) c = 0;
                int d = 0, e = 0;
                if (hasChroma)
                {
                    int uvIdx = uvRow + Mathf.Min(col >> 1, uW - 1);
                    d = u[uvIdx] - 128;
                    e = v[uvIdx] - 128;
                }

                int r = (298 * c + 409 * e + 128) >> 8;
                int g = (298 * c - 100 * d - 208 * e + 128) >> 8;
                int b = (298 * c + 516 * d + 128) >> 8;

                rgb[outIdx++] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                rgb[outIdx++] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                rgb[outIdx++] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
            }
        }
    }

    private void OnDestroy()
    {
        _workerRunning = false;
        _jobSignal.Set();
    }
}
