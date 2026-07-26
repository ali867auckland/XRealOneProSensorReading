using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using Unity.XR.XREAL;

/// <summary>
/// DIAGNOSTIC ONLY — attach to CaptureSystem for the first smoke test, remove
/// (or disable) for real sessions.
///
/// Answers one question via logcat: can we reach per-frame RGB exposure time
/// and gain through the XREAL SDK? The SDK's internal frame struct
/// (Unity.XR.XREAL.CameraTextureFrame { timeStamp, gain, exposureTime, texture })
/// carries them, but the public XREALRGBCameraTexture API doesn't expose them —
/// this probe uses reflection to find out whether an accessible member on the
/// texture object (or its base chain / frame provider) holds that struct.
///
/// What it does:
///  1. Once, ~3s after recording starts: dumps every field/property/event of
///     XREALRGBCameraTexture and its base classes to logcat, flagging anything
///     whose name or type mentions frame/gain/exposure/timestamp/provider.
///  2. Every 5s: tries to READ any CameraTextureFrame-typed members it found
///     and logs their gain/exposureTime/timeStamp values.
///
/// Read the results with:  adb logcat -s Unity | grep RGBProbe
/// If values appear and change with lighting → we add gain+exposure to the
/// RGBPOSE format (v11). If nothing is reachable → the fields stay out.
///
/// NOTE (IL2CPP): if the member dump looks suspiciously empty, set Player
/// Settings → Managed Stripping Level to Minimal — stripping can remove
/// unreferenced members that reflection would otherwise see.
/// </summary>
public class RGBMetadataProbe : MonoBehaviour
{
    private float _nextProbeTime;
    private bool _dumped;
    private readonly List<(object target, MemberInfo member)> _frameMembers = new List<(object, MemberInfo)>();

    private const string TAG = "[RGBProbe]";

    private void Update()
    {
        if (Time.time < _nextProbeTime) return;
        _nextProbeTime = Time.time + 5f;

        XREALRGBCameraTexture cam = null;
        try { cam = XREALRGBCameraTexture.Singleton; } catch { }
        if (cam == null)
        {
            Debug.Log($"{TAG} XREALRGBCameraTexture singleton not created yet");
            return;
        }

        if (!_dumped)
        {
            DumpMembers(cam);
            _dumped = true;
        }

        ReadFrameMembers();
    }

    private void DumpMembers(object root)
    {
        var sb = new StringBuilder();
        var visited = new HashSet<Type>();
        var flags = BindingFlags.Public | BindingFlags.NonPublic
                  | BindingFlags.Instance | BindingFlags.Static;

        // Walk the texture object's type hierarchy, and one level into any
        // member that looks like a frame provider / capture context.
        var queue = new Queue<(object target, Type type, string path)>();
        queue.Enqueue((root, root.GetType(), root.GetType().Name));

        int guard = 0;
        while (queue.Count > 0 && guard++ < 40)
        {
            var (target, type, path) = queue.Dequeue();
            for (Type t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(object); t = t.BaseType)
            {
                if (!visited.Add(t)) continue;
                sb.AppendLine($"{TAG} ==== {path} :: {t.FullName} ====");

                foreach (var f in t.GetFields(flags))
                    Note(sb, target, f, f.FieldType, $"{path}.{f.Name}", "field", queue);
                foreach (var p in t.GetProperties(flags))
                    Note(sb, target, p, p.PropertyType, $"{path}.{p.Name}", "prop", queue);
                foreach (var e in t.GetEvents(flags))
                    sb.AppendLine($"{TAG}   event {e.EventHandlerType?.Name} {path}.{e.Name}");
            }
        }

        foreach (var chunk in sb.ToString().Split('\n'))
            if (chunk.Length > 0) Debug.Log(chunk);
        Debug.Log($"{TAG} member dump complete — {_frameMembers.Count} CameraTextureFrame member(s) found");
    }

    private void Note(StringBuilder sb, object target, MemberInfo m, Type mType,
                      string path, string kind, Queue<(object, Type, string)> queue)
    {
        string lower = (m.Name + mType.Name).ToLowerInvariant();
        bool interesting = lower.Contains("frame") || lower.Contains("gain")
                        || lower.Contains("exposure") || lower.Contains("timestamp")
                        || lower.Contains("provider") || lower.Contains("context");
        sb.AppendLine($"{TAG}   {kind} {mType.Name} {path}{(interesting ? "   <== INTERESTING" : "")}");

        if (mType == typeof(CameraTextureFrame))
            _frameMembers.Add((target, m));

        // Descend one level into provider/context-ish reference members
        if (interesting && !mType.IsValueType && mType != typeof(string)
            && !typeof(Texture).IsAssignableFrom(mType) && target != null)
        {
            try
            {
                object value = GetValue(target, m);
                if (value != null)
                    queue.Enqueue((value, value.GetType(), path));
            }
            catch { }
        }
    }

    private void ReadFrameMembers()
    {
        if (_frameMembers.Count == 0) return;
        foreach (var (target, member) in _frameMembers)
        {
            try
            {
                object v = GetValue(target, member);
                if (v is CameraTextureFrame frame)
                {
                    Debug.Log($"{TAG} FRAME via {member.Name}: timeStamp={frame.timeStamp} " +
                              $"gain={frame.gain} exposureTime={frame.exposureTime}");
                }
            }
            catch (Exception e)
            {
                Debug.Log($"{TAG} read {member.Name} failed: {e.GetType().Name}");
            }
        }
    }

    private static object GetValue(object target, MemberInfo m)
    {
        switch (m)
        {
            case FieldInfo f: return f.GetValue(f.IsStatic ? null : target);
            case PropertyInfo p when p.CanRead && p.GetIndexParameters().Length == 0:
                return p.GetValue(p.GetGetMethod(true).IsStatic ? null : target);
            default: return null;
        }
    }
}
