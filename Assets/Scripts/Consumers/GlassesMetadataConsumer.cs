using UnityEngine;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

/// <summary>
/// One-shot fetch of glasses metadata via the UNOFFICIAL TCP control port at
/// 169.254.2.1:52999 (same USB link-local interface as the IMU stream on 52998;
/// protocol reverse-engineered by Skarian/one-xr).
///
/// Fetched once when recording starts, on a background thread, all failures
/// non-fatal:
///   GET_ID               (0x2729) → device id string
///   GET_SOFTWARE_VERSION (0x271D) → firmware version string
///   GET_DSP_VERSION      (0x272D) → DSP version string
///   GET_CONFIG           (0x271F) → FACTORY CALIBRATION JSON — includes:
///       RGB_camera.device_1: fc (focal), cc (principal point), kc[5]
///           distortion (k1,k2,p1,p2,k3), resolution, rolling shutter time
///           — i.e. the Eye intrinsics the SDK does not expose!
///       IMU.device_1: accel_bias, gyro_bias, gyro_bias_temp_data table,
///           noise model, calibration matrices
///       SLAM_camera.device_1 (if present): imu_p_cam / imu_q_cam — the
///           IMU→camera extrinsic
///       display calibration, FSN (serial), glasses_version
///
/// Outputs (Application.persistentDataPath):
///   glasses_config_<ts>.json  — the raw factory-calibration JSON, verbatim
///   glasses_meta_<ts>.txt     — id/version strings + fetch status
/// Parse laptop-side with python_readers/xreal_glasses_config.py.
///
/// PROTOCOL (per one-xr XrControlProtocol/XrControlSession):
///   Request : magic(u16 BE) + length(u32 BE = body+4) + txId(u32 BE, MSB set)
///             + body {0x18, 0x00} for all GET-property commands
///   Response: magic(u16 BE) + length(u32 BE) + txId(u32 BE, MSB clear) + payload
///   Payload : varint-tagged — root tag 0x22, len, nested; nested tag 0x12,
///             len, UTF-8 string. Unsolicited KEY_STATE_CHANGE (0x272E) frames
///             may interleave and are skipped.
/// </summary>
public class GlassesMetadataConsumer : MonoBehaviour
{
    [Header("Connection")]
    public string glassesIP = "169.254.2.1";
    public int controlPort = 52999;
    public int timeoutMs = 3000;

    [Header("Status (read-only)")]
    public bool fetchCompleted;
    public bool configObtained;

    private Thread _thread;
    private volatile bool _cancelled;

    private const ushort MAGIC_GET_CONFIG = 0x271F;
    private const ushort MAGIC_GET_SOFTWARE_VERSION = 0x271D;
    private const ushort MAGIC_GET_DSP_VERSION = 0x272D;
    private const ushort MAGIC_GET_ID = 0x2729;
    private const ushort MAGIC_KEY_STATE_CHANGE = 0x272E;

    public void OnRecordingStarted()
    {
        if (_thread != null && _thread.IsAlive) return;
        fetchCompleted = false;
        configObtained = false;
        _cancelled = false;
        _thread = new Thread(FetchAll) { IsBackground = true, Name = "GlassesMeta" };
        _thread.Start();
    }

    public void OnRecordingStopped()
    {
        _cancelled = true; // one-shot; just don't let it linger past the session
    }

    private void FetchAll()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var meta = new StringBuilder();
        meta.AppendLine($"fetched_at_unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        meta.AppendLine($"timestamp_ns={BinaryFileWriter.GetTimestampNs()}");

        try
        {
            using (var client = new TcpClient())
            {
                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;
                var connect = client.BeginConnect(glassesIP, controlPort, null, null);
                if (!connect.AsyncWaitHandle.WaitOne(timeoutMs))
                    throw new TimeoutException("connect timeout");
                client.EndConnect(connect);

                using (var stream = client.GetStream())
                {
                    int tx = 1;
                    FetchString(stream, MAGIC_GET_ID, tx++, "device_id", meta);
                    FetchString(stream, MAGIC_GET_SOFTWARE_VERSION, tx++, "software_version", meta);
                    FetchString(stream, MAGIC_GET_DSP_VERSION, tx++, "dsp_version", meta);

                    string config = FetchString(stream, MAGIC_GET_CONFIG, tx++, "config", meta, logValue: false);
                    if (!string.IsNullOrEmpty(config))
                    {
                        string cfgPath = Path.Combine(Application.persistentDataPath,
                                                      $"glasses_config_{stamp}.json");
                        File.WriteAllText(cfgPath, config);
                        configObtained = true;
                        meta.AppendLine($"config_file=glasses_config_{stamp}.json");
                        meta.AppendLine($"config_bytes={config.Length}");
                        Debug.Log($"[GlassesMeta] Factory config saved ({config.Length} bytes): {cfgPath}");
                    }
                }
            }
        }
        catch (Exception e)
        {
            meta.AppendLine($"error={e.GetType().Name}: {e.Message}");
            Debug.LogWarning($"[GlassesMeta] Metadata fetch failed (non-fatal): {e.Message} — " +
                             "glasses attached? ethernet enabled in developer menu?");
        }
        finally
        {
            try
            {
                string metaPath = Path.Combine(Application.persistentDataPath,
                                               $"glasses_meta_{stamp}.txt");
                File.WriteAllText(metaPath, meta.ToString());
                Debug.Log($"[GlassesMeta] Metadata written: {metaPath}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[GlassesMeta] Failed writing meta file: {e.Message}");
            }
            fetchCompleted = true;
        }
    }

    /// <summary>Send one GET-property transaction and parse the string response.</summary>
    private string FetchString(NetworkStream stream, ushort magic, int txId,
                               string label, StringBuilder meta, bool logValue = true)
    {
        if (_cancelled) return null;
        try
        {
            SendRequest(stream, magic, txId);
            byte[] payload = ReadResponse(stream, magic, txId);
            string value = ParseStringProperty(payload);
            meta.AppendLine($"{label}={(logValue ? value : "(saved separately)")}");
            if (logValue) Debug.Log($"[GlassesMeta] {label}: {value}");
            return value;
        }
        catch (Exception e)
        {
            meta.AppendLine($"{label}_error={e.GetType().Name}: {e.Message}");
            Debug.LogWarning($"[GlassesMeta] {label} fetch failed: {e.Message}");
            return null;
        }
    }

    private static void SendRequest(NetworkStream stream, ushort magic, int txId)
    {
        // body = GET-property request {0x18, 0x00}; frame length = body + 4 (txId)
        byte[] frame = new byte[6 + 4 + 2];
        frame[0] = (byte)(magic >> 8);
        frame[1] = (byte)(magic & 0xFF);
        WriteInt32BE(frame, 2, 2 + 4);
        WriteInt32BE(frame, 6, unchecked(txId | int.MinValue)); // MSB marks outbound
        frame[10] = 0x18;
        frame[11] = 0x00;
        stream.Write(frame, 0, frame.Length);
        stream.Flush();
    }

    /// <summary>Read frames until the response matching (magic, txId) arrives.
    /// Skips unsolicited frames (e.g. key events). Bounded to 32 frames.</summary>
    private byte[] ReadResponse(NetworkStream stream, ushort magic, int txId)
    {
        for (int i = 0; i < 32; i++)
        {
            byte[] header = ReadExact(stream, 6);
            int rMagic = (header[0] << 8) | header[1];
            int length = ReadInt32BE(header, 2);
            if (length < 0 || length > 4 * 1024 * 1024)
                throw new IOException($"implausible frame length {length}");

            byte[] body = ReadExact(stream, length);

            if (rMagic == MAGIC_KEY_STATE_CHANGE || body.Length < 4)
                continue; // unsolicited event or malformed — skip

            int rTx = ReadInt32BE(body, 0) & int.MaxValue;
            if (rMagic != magic || rTx != txId)
                continue; // response to something else — skip

            byte[] payload = new byte[body.Length - 4];
            Array.Copy(body, 4, payload, 0, payload.Length);
            return payload;
        }
        throw new IOException("no matching response in 32 frames");
    }

    /// <summary>Parse: root tag 0x22 + varint len + nested(tag 0x12 + varint len + utf8).</summary>
    private static string ParseStringProperty(byte[] payload)
    {
        int off = 0;
        int rootTag = ReadVarint(payload, ref off);
        if (rootTag != 0x22) throw new IOException($"unexpected root tag 0x{rootTag:X}");
        int rootLen = ReadVarint(payload, ref off);
        int nestedEnd = off + rootLen;
        if (nestedEnd > payload.Length) throw new IOException("root length overruns payload");

        int tag = ReadVarint(payload, ref off);
        if (tag != 0x12) throw new IOException($"unexpected value tag 0x{tag:X}");
        int len = ReadVarint(payload, ref off);
        if (off + len > nestedEnd) throw new IOException("string length overruns nested body");
        return Encoding.UTF8.GetString(payload, off, len);
    }

    private static int ReadVarint(byte[] buf, ref int off)
    {
        int shift = 0;
        long result = 0;
        while (shift < 35)
        {
            if (off >= buf.Length) throw new IOException("varint truncated");
            byte b = buf[off++];
            result |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (result > int.MaxValue) throw new IOException("varint too large");
                return (int)result;
            }
            shift += 7;
        }
        throw new IOException("varint too long");
    }

    private static byte[] ReadExact(NetworkStream stream, int count)
    {
        byte[] buf = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = stream.Read(buf, got, count - got);
            if (n <= 0) throw new EndOfStreamException($"expected {count} bytes, got {got}");
            got += n;
        }
        return buf;
    }

    private static void WriteInt32BE(byte[] buf, int off, int value)
    {
        buf[off] = (byte)((value >> 24) & 0xFF);
        buf[off + 1] = (byte)((value >> 16) & 0xFF);
        buf[off + 2] = (byte)((value >> 8) & 0xFF);
        buf[off + 3] = (byte)(value & 0xFF);
    }

    private static int ReadInt32BE(byte[] buf, int off)
    {
        return (buf[off] << 24) | (buf[off + 1] << 16) | (buf[off + 2] << 8) | buf[off + 3];
    }

    private void OnDestroy()
    {
        _cancelled = true;
    }
}
