using UnityEngine;
using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading;

/// <summary>
/// Captures raw IMU data from XREAL One Pro glasses via the UNOFFICIAL TCP
/// interface at 169.254.2.1:52998 (glasses' USB link-local ethernet; enable
/// "ethernet" in the glasses' developer menu). Reverse-engineered protocol —
/// may break with glasses firmware updates.
///
/// PROTOCOL (verified against SamiMitwalli/One-Pro-IMU-Retriever-Demo,
/// Skarian/one-xr, rohitsangwan01/xreal_one_driver — all agree):
///   No handshake: connect and read. Stream framing per report:
///     [0x28|0x27][0x36][len u32 BIG-endian, always 0x80=128][128-byte body]
///   Body (all little-endian):
///     0x00  u64  device id
///     0x08  u64  timestamp — glasses monotonic clock, NANOSECONDS
///     0x18  u32  report type: 0x0B = IMU, 0x04 = MAGNETOMETER
///     0x1C  f32×3  gyro x,y,z   (rad/s)
///     0x28  f32×3  accel x,y,z  (m/s²)
///     0x34  f32×3  mag x,y,z    (units undocumented)
///     0x40  f32  temperature °C
///     0x44  u8   imu id;  0x45 u24 rolling frame counter
///   Values arrive in WIRE frame — no axis remap is applied here; remap offline.
///   Rate: ~1 kHz IMU reports + a few hundred Hz MAG reports interleaved.
///
/// Every IMU report is written (full rate — ~79 bytes × 1 kHz ≈ 4.7 MB/min).
/// The latest MAG report is merged into each written sample.
///
/// Binary format "IMURAW" version 1 (same layout as phone_imu — one Python reader
/// for both; see python_readers/xreal_imu_reader.py):
///   Header: "IMURAW\0\0" (8) + version (int32) = 1 + target_rate_hz (int32; 0 = full rate)
///   Per-sample (79 bytes):
///     frame_index (uint32) + unity_time (float32) + timestamp_ns (int64, session stopwatch clock at ARRIVAL)
///     accel_x/y/z (3f) + gyro_x/y/z (3f) + mag_x/y/z (3f)
///     accel_ts (int64) + gyro_ts (int64) + mag_ts (int64)   — GLASSES device clock, ns
///     accel_valid (byte) + gyro_valid (byte) + mag_valid (byte)
/// </summary>
public class GlassesImuConsumer : MonoBehaviour
{
    [Header("Connection")]
    public string glassesIP = "169.254.2.1";
    public int glassesPort = 52998;

    [Tooltip("Seconds between reconnect attempts while recording")]
    public float reconnectIntervalSec = 2f;

    [Header("Status (read-only)")]
    public bool connected;
    public int samplesWritten;
    public int droppedSamples;

    private BinaryFileWriter _writer;
    private uint _frameIndex;

    private Thread _readThread;
    private volatile bool _running;

    private struct ImuSample
    {
        public float ax, ay, az, gx, gy, gz, mx, my, mz;
        public long deviceTs;   // glasses clock, ns (accel+gyro share one report)
        public long magTs;
        public byte magValid;
        public long arrivalNs;  // session stopwatch clock
    }

    private readonly ConcurrentQueue<ImuSample> _sampleQueue = new ConcurrentQueue<ImuSample>();
    private const int MAX_QUEUE = 8192; // ~8 s of backlog at 1 kHz

    // Latest magnetometer report (read thread only, then copied into samples)
    private float _mx, _my, _mz;
    private long _magTs;
    private byte _magValid;

    private const int FORMAT_VERSION = 1;
    private const int BODY_SIZE = 128;
    private const int FRAME_SIZE = 6 + BODY_SIZE;
    private const uint REPORT_IMU = 0x0B;
    private const uint REPORT_MAG = 0x04;

    public void OnRecordingStarted()
    {
        _writer = new BinaryFileWriter("glasses_imu", flushInterval: 1000);
        _frameIndex = 0;
        samplesWritten = 0;
        droppedSamples = 0;

        _writer.WriteMagic("IMURAW");
        _writer.WriteInt32(FORMAT_VERSION);
        _writer.WriteInt32(0); // 0 = full rate (no decimation)

        _running = true;
        _readThread = new Thread(TcpReadLoop) { IsBackground = true, Name = "GlassesIMU" };
        _readThread.Start();

        Debug.Log("[GlassesIMU] Recording started, connecting to glasses...");
    }

    public void OnRecordingStopped()
    {
        _running = false;
        _readThread?.Join(2000);
        _readThread = null;

        DrainQueue(); // write whatever is still buffered

        _writer?.Dispose();
        _writer = null;
        connected = false;

        Debug.Log($"[GlassesIMU] Recording stopped ({samplesWritten} samples, {droppedSamples} dropped)");
    }

    public void OnFlushRequested()
    {
        _writer?.Flush();
    }

    private void Update()
    {
        if (_writer == null || !_writer.IsOpen) return;
        if (!CaptureManager.Instance.isRecording) return;
        DrainQueue();
    }

    private void DrainQueue()
    {
        while (_sampleQueue.TryDequeue(out ImuSample s))
        {
            _writer.WriteSamplePreamble(_frameIndex, Time.time, s.arrivalNs);

            _writer.WriteFloat(s.ax); _writer.WriteFloat(s.ay); _writer.WriteFloat(s.az);
            _writer.WriteFloat(s.gx); _writer.WriteFloat(s.gy); _writer.WriteFloat(s.gz);
            _writer.WriteFloat(s.mx); _writer.WriteFloat(s.my); _writer.WriteFloat(s.mz);

            _writer.WriteInt64(s.deviceTs); // accel ts
            _writer.WriteInt64(s.deviceTs); // gyro ts (same report)
            _writer.WriteInt64(s.magTs);

            _writer.WriteByte(1);           // accel valid
            _writer.WriteByte(1);           // gyro valid
            _writer.WriteByte(s.magValid);

            _writer.ConditionalFlush();
            _frameIndex++;
            samplesWritten++;
        }
    }

    // ------------------------------------------------------------- read thread

    private void TcpReadLoop()
    {
        byte[] rxBuf = new byte[65536];
        int rxLen = 0;
        byte[] readChunk = new byte[4096];

        while (_running)
        {
            TcpClient client = null;
            NetworkStream stream = null;

            try
            {
                client = new TcpClient { ReceiveTimeout = 2000 };
                client.Connect(glassesIP, glassesPort);
                stream = client.GetStream();
                connected = true;
                rxLen = 0;
                Debug.Log($"[GlassesIMU] Connected to {glassesIP}:{glassesPort}");

                while (_running)
                {
                    int bytesRead;
                    try
                    {
                        bytesRead = stream.Read(readChunk, 0, readChunk.Length);
                    }
                    catch (System.IO.IOException)
                    {
                        continue; // read timeout — keep waiting, connection may be idle
                    }

                    if (bytesRead <= 0) break; // connection closed by glasses

                    if (rxLen + bytesRead > rxBuf.Length)
                        rxLen = 0; // pathological — reset instead of overflowing

                    Buffer.BlockCopy(readChunk, 0, rxBuf, rxLen, bytesRead);
                    rxLen += bytesRead;
                    rxLen = ParseFrames(rxBuf, rxLen);
                }
            }
            catch (Exception e)
            {
                if (_running)
                    Debug.LogWarning($"[GlassesIMU] Connection failed/lost: {e.Message} — " +
                                     "check glasses are attached and ethernet is enabled in the developer menu. Retrying...");
            }
            finally
            {
                connected = false;
                try { stream?.Close(); client?.Close(); } catch { }
            }

            // Reconnect backoff
            for (float t = 0; t < reconnectIntervalSec && _running; t += 0.1f)
                Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Scan the receive buffer for complete frames, parse them, and compact
    /// leftover bytes to the front. Returns the new buffer length.
    /// </summary>
    private int ParseFrames(byte[] buf, int len)
    {
        int pos = 0;
        while (len - pos >= FRAME_SIZE)
        {
            if ((buf[pos] != 0x28 && buf[pos] != 0x27) || buf[pos + 1] != 0x36)
            {
                pos++;
                continue;
            }

            // Body length is BIG-endian u32 and must be 128
            uint bodyLen = ((uint)buf[pos + 2] << 24) | ((uint)buf[pos + 3] << 16)
                         | ((uint)buf[pos + 4] << 8) | buf[pos + 5];
            if (bodyLen != BODY_SIZE)
            {
                pos++; // not a real frame header — resync
                continue;
            }

            ParseBody(buf, pos + 6);
            pos += FRAME_SIZE;
        }

        // Compact leftovers
        int remaining = len - pos;
        if (remaining > 0 && pos > 0)
            Buffer.BlockCopy(buf, pos, buf, 0, remaining);
        return remaining;
    }

    private void ParseBody(byte[] b, int o)
    {
        long deviceTs = BitConverter.ToInt64(b, o + 0x08);
        uint reportType = BitConverter.ToUInt32(b, o + 0x18);

        if (reportType == REPORT_MAG)
        {
            _mx = BitConverter.ToSingle(b, o + 0x34);
            _my = BitConverter.ToSingle(b, o + 0x38);
            _mz = BitConverter.ToSingle(b, o + 0x3C);
            _magTs = deviceTs;
            _magValid = 1;
            return;
        }

        if (reportType != REPORT_IMU) return;

        if (_sampleQueue.Count >= MAX_QUEUE)
        {
            droppedSamples++;
            return;
        }

        _sampleQueue.Enqueue(new ImuSample
        {
            gx = BitConverter.ToSingle(b, o + 0x1C),
            gy = BitConverter.ToSingle(b, o + 0x20),
            gz = BitConverter.ToSingle(b, o + 0x24),
            ax = BitConverter.ToSingle(b, o + 0x28),
            ay = BitConverter.ToSingle(b, o + 0x2C),
            az = BitConverter.ToSingle(b, o + 0x30),
            mx = _mx, my = _my, mz = _mz,
            deviceTs = deviceTs,
            magTs = _magTs,
            magValid = _magValid,
            arrivalNs = BinaryFileWriter.GetTimestampNs(),
        });
    }

    private void OnDestroy()
    {
        _running = false;
    }
}
