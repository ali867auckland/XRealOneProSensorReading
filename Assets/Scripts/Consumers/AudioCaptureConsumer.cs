using UnityEngine;

/// <summary>
/// Captures audio via Unity's Microphone API.
///
/// SOURCE: whether the XREAL One Pro's 4-mic array surfaces as an Android audio
/// input over USB-C is UNDOCUMENTED. This consumer logs every available input
/// device at start — check logcat on the first run. If the glasses mics don't
/// appear, capture falls back to the phone's default mic (still useful, and the
/// phone is physically near the wearer).
///
/// RATE: requested 48 kHz, clamped to the device's supported range
///       (Microphone.GetDeviceCaps). Mono — Unity's Microphone API cannot do
///       multi-channel; per-channel quad-mic access would need NDK AAudio.
///
/// Binary format "MLAUDCAP" version 1 (ML2-compatible layout — see python_readers/xreal_audio_reader.py):
///   Header: "MLAUDCAP" (8) + version (int32) + sampleRate (int32)
///           + channels (int32) + bitsPerSample (int32) = 16
///   Per-chunk:
///     frame_index (uint32) + unity_time (float32) + timestamp_ns (int64)
///     num_samples (uint32) + pcm_data (int16[num_samples × channels])
/// </summary>
public class AudioCaptureConsumer : MonoBehaviour
{
    [Header("Audio Settings")]
    public int sampleRate = 48000;
    public float chunkDurationSec = 0.1f;

    private BinaryFileWriter _writer;
    private uint _frameIndex;
    private AudioClip _micClip;
    private int _lastReadPos;
    private string _micDevice;
    private float[] _floatBuffer;
    private byte[] _pcmBuffer;
    private int _actualSampleRate;

    private const int FORMAT_VERSION = 1;
    private const int CHANNELS = 1; // Unity Microphone API is mono
    private const int BITS_PER_SAMPLE = 16;

    public void OnRecordingStarted()
    {
        if (Microphone.devices.Length == 0)
        {
            Debug.LogWarning("[Audio] No microphone devices available (RECORD_AUDIO permission?) — audio disabled");
            return;
        }

        // Log all devices so the first run reveals whether the glasses mics
        // show up as a separate USB audio input.
        foreach (var dev in Microphone.devices)
        {
            Microphone.GetDeviceCaps(dev, out int minFreq, out int maxFreq);
            Debug.Log($"[Audio] Device: '{dev}' ({minFreq}-{maxFreq} Hz)");
        }

        _micDevice = Microphone.devices[0];
        Microphone.GetDeviceCaps(_micDevice, out int lo, out int hi);
        _actualSampleRate = sampleRate;
        if (hi > 0) _actualSampleRate = Mathf.Clamp(sampleRate, lo, hi);
        if (_actualSampleRate != sampleRate)
            Debug.LogWarning($"[Audio] Requested {sampleRate} Hz, device supports {lo}-{hi} — using {_actualSampleRate}");

        _micClip = Microphone.Start(_micDevice, true, 10, _actualSampleRate);
        if (_micClip == null)
        {
            Debug.LogError("[Audio] Microphone.Start failed — audio disabled");
            return;
        }

        int maxChunkSamples = Mathf.Max(256, (int)(chunkDurationSec * _actualSampleRate));
        _floatBuffer = new float[maxChunkSamples * CHANNELS];
        _pcmBuffer = new byte[maxChunkSamples * CHANNELS * 2];
        _lastReadPos = 0;
        _frameIndex = 0;

        _writer = new BinaryFileWriter("audio", flushInterval: 100);
        _writer.WriteMagic("MLAUDCAP");
        _writer.WriteInt32(FORMAT_VERSION);
        _writer.WriteInt32(_actualSampleRate);
        _writer.WriteInt32(CHANNELS);
        _writer.WriteInt32(BITS_PER_SAMPLE);

        Debug.Log($"[Audio] Recording started: '{_micDevice}' @ {_actualSampleRate} Hz");
    }

    public void OnRecordingStopped()
    {
        if (_micDevice != null && Microphone.IsRecording(_micDevice))
            Microphone.End(_micDevice);
        _micClip = null;

        _writer?.Dispose();
        _writer = null;
        Debug.Log("[Audio] Recording stopped");
    }

    public void OnFlushRequested()
    {
        _writer?.Flush();
    }

    private void Update()
    {
        if (_writer == null || !_writer.IsOpen) return;
        if (!CaptureManager.Instance.isRecording) return;
        if (_micClip == null) return;

        int currentPos = Microphone.GetPosition(_micDevice);
        if (currentPos == _lastReadPos) return;

        int available = currentPos > _lastReadPos
            ? currentPos - _lastReadPos
            : (_micClip.samples - _lastReadPos) + currentPos; // ring wrapped

        // Read at most one chunk per Update; the rest is picked up next frame.
        int chunkCapacity = _floatBuffer.Length / CHANNELS;
        int samplesToRead = Mathf.Min(available, chunkCapacity);
        if (samplesToRead <= 0) return;

        // GetData fills the whole buffer starting at the offset (wrapping);
        // only the first samplesToRead entries are consumed below.
        _micClip.GetData(_floatBuffer, _lastReadPos);
        _lastReadPos = (_lastReadPos + samplesToRead) % _micClip.samples;

        long timestampNs = BinaryFileWriter.GetTimestampNs();
        _writer.WriteSamplePreamble(_frameIndex, Time.time, timestampNs);
        _writer.WriteUInt32((uint)samplesToRead);

        // float [-1,1] → int16 LE, packed into a reusable buffer (no per-sample allocs)
        int totalSamples = samplesToRead * CHANNELS;
        for (int i = 0; i < totalSamples; i++)
        {
            short pcm = (short)(Mathf.Clamp(_floatBuffer[i], -1f, 1f) * 32767f);
            _pcmBuffer[2 * i] = (byte)(pcm & 0xFF);
            _pcmBuffer[2 * i + 1] = (byte)((pcm >> 8) & 0xFF);
        }
        _writer.WriteBytes(_pcmBuffer, 0, totalSamples * 2);

        _writer.ConditionalFlush();
        _frameIndex++;
    }
}
