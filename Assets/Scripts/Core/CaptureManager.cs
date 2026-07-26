using UnityEngine;
using UnityEngine.XR;
using System.Collections;
using System.Collections.Generic;

/// <summary>
/// Master capture lifecycle controller.
/// Attach to the "CaptureSystem" GameObject together with all consumer scripts
/// (broadcasts use BroadcastMessage, which reaches this GameObject and its children).
/// Must initialize BEFORE any consumer scripts — set Script Execution Order to -100.
///
/// Responsibilities:
/// - Request Android permissions at startup (and WAIT for them before recording)
/// - Provide shared state (recording flag, sync anchors, tracking state)
/// - Coordinate start/stop of all consumers
/// - Write the sync file that anchors the session clock to wall-clock time
/// </summary>
public class CaptureManager : MonoBehaviour
{
    public static CaptureManager Instance { get; private set; }

    [Header("Recording Control")]
    public bool autoStartRecording = true;

    [Tooltip("Auto-stop after this many seconds. 0 = record until app quits.")]
    public float maxRecordingSeconds = 0f;

    [Tooltip("Stop (and finalize files) when the app is backgrounded, instead of just flushing.")]
    public bool stopOnApplicationPause = false;

    public bool isRecording { get; private set; }

    [Header("Frame Rate Targets")]
    // X1 chip tracks internally at sub-3ms latency; Unity polls per-frame, so this
    // is effectively capped by render fps (display refreshes at 120Hz).
    public int headTrackingHz = 120;

    // XREAL Eye actual delivery resolution/fps via XREALRGBCameraTexture is
    // UNDOCUMENTED — measure on first run. 15 fps target keeps JPEG encoding
    // and storage manageable; raise once measured headroom is known.
    public int rgbCameraHz = 15;

    // Audio sample rate (Android AudioRecord default). Not a frame rate.
    public int audioHz = 48000;

    // ---- Sync anchors (see BinaryFileWriter.GetTimestampNs) ----
    // Captured at the same instant in StartRecording(); written to sync_*.txt.
    public long SessionStartUnixMs { get; private set; }
    public long SessionStartTimestampNs { get; private set; }
    public float SessionStartTime { get; private set; }

    // Tracking state (shared so consumers can check before writing)
    public bool IsTracking6DoF { get; private set; }
    public InputTrackingState CurrentTrackingState { get; private set; }

    public bool PermissionsGranted { get; private set; }

    private float _recordingStartedAt;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
        // DontDestroyOnLoad only works on root objects; CaptureSystem usually
        // sits under XR Origin, and this is a single-scene app anyway.
        if (transform.parent == null)
            DontDestroyOnLoad(gameObject);
    }

    private IEnumerator Start()
    {
        Debug.Log("[CaptureManager] Initializing...");

        yield return RequestPermissions();

        // Log tracking origin mode (diagnostic)
        var xrInputSubsystems = new List<XRInputSubsystem>();
        SubsystemManager.GetSubsystems(xrInputSubsystems);
        foreach (var subsystem in xrInputSubsystems)
        {
            if (subsystem.running)
                Debug.Log($"[CaptureManager] Tracking origin mode: {subsystem.GetTrackingOriginMode()}");
        }

        if (autoStartRecording)
        {
            yield return new WaitForSeconds(0.5f); // Let subsystems settle
            StartRecording();
        }
    }

    private IEnumerator RequestPermissions()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        // NOTE: WRITE_EXTERNAL_STORAGE is NOT needed — Application.persistentDataPath
        // is app-scoped storage. INTERNET (for the glasses IMU TCP stream) is a
        // manifest/install-time permission: set Player Settings → Internet Access → Require.
        string[] permissions = new string[]
        {
            "android.permission.CAMERA",
            "android.permission.RECORD_AUDIO",
        };

        foreach (string perm in permissions)
        {
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(perm))
                UnityEngine.Android.Permission.RequestUserPermission(perm);

            // Wait (with timeout) until the user answers the dialog — starting
            // the mic or camera before RECORD_AUDIO/CAMERA is granted fails silently.
            float deadline = Time.realtimeSinceStartup + 15f;
            while (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(perm)
                   && Time.realtimeSinceStartup < deadline)
            {
                yield return new WaitForSeconds(0.25f);
            }

            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(perm))
                Debug.LogWarning($"[CaptureManager] Permission NOT granted: {perm} — dependent consumers will produce no data");
        }
#endif
        PermissionsGranted = true;
        yield return null;
    }

    public void StartRecording()
    {
        if (isRecording) return;
        isRecording = true;
        _recordingStartedAt = Time.time;

        // Capture the sync anchor pair AT THE SAME INSTANT — this is what lets
        // the Python side map every stream's stopwatch-ns timestamps to unix time.
        SessionStartUnixMs = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SessionStartTimestampNs = BinaryFileWriter.GetTimestampNs();
        SessionStartTime = Time.time;

        WriteSyncFile();

        Debug.Log("[CaptureManager] Recording STARTED");
        BroadcastMessage("OnRecordingStarted", SendMessageOptions.DontRequireReceiver);
    }

    public void StopRecording()
    {
        if (!isRecording) return;
        isRecording = false;
        Debug.Log("[CaptureManager] Recording STOPPED");
        BroadcastMessage("OnRecordingStopped", SendMessageOptions.DontRequireReceiver);
    }

    private void Update()
    {
        UpdateTrackingState();

        if (isRecording && maxRecordingSeconds > 0f
            && Time.time - _recordingStartedAt >= maxRecordingSeconds)
        {
            Debug.Log($"[CaptureManager] Max duration ({maxRecordingSeconds}s) reached — stopping");
            StopRecording();
        }
    }

    private void UpdateTrackingState()
    {
        var head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
        if (head.isValid)
        {
            if (head.TryGetFeatureValue(CommonUsages.trackingState, out InputTrackingState trackingState))
            {
                CurrentTrackingState = trackingState;
                IsTracking6DoF = (trackingState & InputTrackingState.Position) != 0
                              && (trackingState & InputTrackingState.Rotation) != 0;
            }
        }
    }

    private void WriteSyncFile()
    {
        string syncPath = System.IO.Path.Combine(
            Application.persistentDataPath,
            $"sync_{System.DateTime.Now:yyyyMMdd_HHmmss}.txt"
        );

        string content = $"unix_start_ms={SessionStartUnixMs}\n"
                        + $"timestamp_ns_at_start={SessionStartTimestampNs}\n"
                        + $"unity_start_time={SessionStartTime}\n"
                        + $"device=xreal_one_pro\n"
                        + $"compute_unit={SystemInfo.deviceModel}\n"
                        + $"os={SystemInfo.operatingSystem}\n"
                        + $"app_version={Application.version}\n";

        System.IO.File.WriteAllText(syncPath, content);
        Debug.Log($"[CaptureManager] Sync file written: {syncPath}");
    }

    private void OnApplicationPause(bool paused)
    {
        if (!paused || !isRecording) return;

        if (stopOnApplicationPause)
            StopRecording();
        else
            BroadcastMessage("OnFlushRequested", SendMessageOptions.DontRequireReceiver);
    }

    private void OnApplicationQuit()
    {
        if (isRecording) StopRecording();
    }

    private void OnDestroy()
    {
        if (isRecording) StopRecording();
    }
}
