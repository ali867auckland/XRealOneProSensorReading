using System;
using System.IO;
using UnityEngine;

/// <summary>
/// Shared binary file writer used by all sensor consumers.
/// Same convention as the ML2 pipeline — 8-byte magic header + version + config + timestamped samples.
/// All writes are little-endian (BinaryWriter default; ARM64 Android is little-endian).
///
/// THREADING: not thread-safe. Each instance must be used from ONE thread only
/// (consumers that receive data on background threads should queue samples and
/// write from Update(), or own the writer entirely on the worker thread and
/// guard Flush() with their own lock).
/// </summary>
public class BinaryFileWriter : IDisposable
{
    private FileStream _stream;
    private BinaryWriter _writer;
    private string _filePath;
    private int _flushCounter;
    private int _flushInterval;
    private bool _disposed;

    public string FilePath => _filePath;
    public bool IsOpen => !_disposed && _stream != null && _stream.CanWrite;

    /// <summary>
    /// Create a new binary file in Application.persistentDataPath.
    /// </summary>
    /// <param name="prefix">File prefix, e.g. "headpose"</param>
    /// <param name="flushInterval">Flush to disk every N writes (stagger across consumers to avoid I/O storms)</param>
    public BinaryFileWriter(string prefix, int flushInterval = 180)
    {
        _flushInterval = flushInterval;
        _flushCounter = 0;

        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        _filePath = Path.Combine(Application.persistentDataPath, $"{prefix}_{timestamp}.bin");

        try
        {
            _stream = new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            _writer = new BinaryWriter(_stream);
            Debug.Log($"[BinaryFileWriter] Opened: {_filePath}");
        }
        catch (Exception e)
        {
            _stream = null;
            _writer = null;
            Debug.LogError($"[BinaryFileWriter] Failed to open {_filePath}: {e.Message}");
        }
    }

    // --- Header writing helpers ---

    /// <summary>
    /// Write 8-byte magic header (null-padded if shorter than 8 chars).
    /// </summary>
    public void WriteMagic(string magic)
    {
        if (!IsOpen) return;
        byte[] magicBytes = new byte[8];
        byte[] src = System.Text.Encoding.ASCII.GetBytes(magic);
        Array.Copy(src, magicBytes, Math.Min(src.Length, 8));
        _writer.Write(magicBytes);
    }

    public void WriteInt16(short value)   { if (IsOpen) _writer.Write(value); }
    public void WriteInt32(int value)     { if (IsOpen) _writer.Write(value); }
    public void WriteUInt32(uint value)   { if (IsOpen) _writer.Write(value); }
    public void WriteInt64(long value)    { if (IsOpen) _writer.Write(value); }
    public void WriteUInt64(ulong value)  { if (IsOpen) _writer.Write(value); }
    public void WriteFloat(float value)   { if (IsOpen) _writer.Write(value); }
    public void WriteDouble(double value) { if (IsOpen) _writer.Write(value); }
    public void WriteByte(byte value)     { if (IsOpen) _writer.Write(value); }
    public void WriteBytes(byte[] data)   { if (IsOpen) _writer.Write(data); }
    public void WriteBytes(byte[] data, int offset, int count) { if (IsOpen) _writer.Write(data, offset, count); }
    public void WriteBool(bool value)     { if (IsOpen) _writer.Write((byte)(value ? 1 : 0)); }

    /// <summary>
    /// Write the standard per-sample preamble: frame index + Unity time + nanosecond timestamp.
    /// </summary>
    public void WriteSamplePreamble(uint frameIndex, float unityTime, long timestampNs)
    {
        if (!IsOpen) return;
        _writer.Write(frameIndex);
        _writer.Write(unityTime);
        _writer.Write(timestampNs);
    }

    public void WriteVector3(Vector3 v)
    {
        if (!IsOpen) return;
        _writer.Write(v.x);
        _writer.Write(v.y);
        _writer.Write(v.z);
    }

    public void WriteQuaternion(Quaternion q)
    {
        if (!IsOpen) return;
        _writer.Write(q.x);
        _writer.Write(q.y);
        _writer.Write(q.z);
        _writer.Write(q.w);
    }

    public void WritePose(Pose pose)
    {
        WriteVector3(pose.position);
        WriteQuaternion(pose.rotation);
    }

    /// <summary>
    /// Conditionally flush to disk based on staggered interval. Call after each sample write.
    /// </summary>
    public void ConditionalFlush()
    {
        if (!IsOpen) return;
        _flushCounter++;
        if (_flushCounter >= _flushInterval)
        {
            _writer.Flush();
            _flushCounter = 0;
        }
    }

    public void Flush()
    {
        if (!IsOpen) return;
        _writer.Flush();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
                _stream?.Dispose();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[BinaryFileWriter] Error closing {_filePath}: {e.Message}");
            }
            _disposed = true;
            Debug.Log($"[BinaryFileWriter] Closed: {_filePath}");
        }
    }

    /// <summary>
    /// Current nanosecond timestamp from the high-resolution monotonic clock
    /// (System.Diagnostics.Stopwatch). This is the COMMON CLOCK for the whole
    /// session: every consumer stamps its per-sample preamble with it, and
    /// CaptureManager records the (unix_ms ↔ stopwatch_ns) anchor pair in the
    /// sync file, so any sample can be mapped to wall-clock time:
    ///   t_wall_ms = unix_start_ms + (timestamp_ns − timestamp_ns_at_start) / 1e6
    /// Sensor-native timestamps (Android sensor clock, glasses device clock)
    /// are stored as ADDITIONAL fields where available — they are different
    /// clock domains and must not be mixed with this one.
    /// </summary>
    public static long GetTimestampNs()
    {
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
        // Multiply before divide to keep ns precision (Frequency is typically 1e7 or 1e9).
        return (long)(ticks * (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
    }
}
