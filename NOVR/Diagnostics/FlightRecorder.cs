using System;
using System.IO;
using NOVR.VrCamera;
using NuclearOption.SavedMission;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace NOVR.Diagnostics;

// One local sortie. Create BepInEx/config/novr-record-next before launching.
internal sealed class FlightRecorder : MonoBehaviour
{
    private static string ArmFile => Path.Combine(BepInEx.Paths.ConfigPath, "novr-record-next");
    private Aircraft? _aircraft;
    private BinaryWriter? _writer;
    private int _frame = -1;
    private double _start, _simulationStart, _nextFlush;

    internal static void AttachIfArmed(GameObject core)
    {
        if (File.Exists(ArmFile)) core.AddComponent<FlightRecorder>();
    }

    private void OnEnable()
    {
        Debug.Log("[NOVR] Flight recorder armed for the next cockpit flight.");
        RenderPipelineManager.beginCameraRendering += Record;
    }

    private void OnDisable()
    {
        RenderPipelineManager.beginCameraRendering -= Record;
        try { _writer?.Dispose(); }
        catch (Exception e) { Debug.LogError($"[NOVR] Flight recording close failed: {e}"); }
        _writer = null;
    }

    private void Update()
    {
        if (_writer != null && (!_aircraft || _aircraft.disabled ||
            !GameManager.GetLocalAircraft(out var current) || current != _aircraft))
            enabled = false;
    }

    private void Record(ScriptableRenderContext context, Camera camera)
    {
        if (_frame == Time.frameCount || camera != APIBus.MainCamera ||
            CameraStateManager.cameraMode != CameraMode.cockpit || DynamicMap.mapMaximized ||
            !XRSettings.enabled || Time.timeScale <= 0) return;
        try
        {
            if (!GameManager.GetLocalAircraft(out var aircraft) || !aircraft || aircraft.disabled ||
                !aircraft.cockpit || !aircraft.cockpit.rb) return;
            var body = aircraft.cockpit.rb.transform;
            var view = camera.transform;
            var now = Time.realtimeSinceStartupAsDouble;
            var first = _writer == null;
            if (first)
            {
                _aircraft = aircraft;
                _start = now;
                _simulationStart = Time.timeAsDouble;
                var dir = Directory.CreateDirectory(Path.Combine(BepInEx.Paths.BepInExRootPath, "NOVR-Flights"));
                var path = Path.Combine(dir.FullName, $"flight-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.novrflight");
                _writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 32768));
                _writer.Write("NOVRflight1");
                _writer.Write(Application.version);
                _writer.Write(Core.CurrentAircraftId ?? aircraft.name);
                _writer.Write(MissionManager.CurrentMission?.Name ?? "");
                _writer.Write(MissionManager.CurrentMission?.MapKey.ToString() ?? "");
                Debug.Log($"[NOVR] Recording flight to {path}");
            }
            if (_aircraft != aircraft) return;
            _frame = Time.frameCount;
            var output = _writer!;
            output.Write(_frame);
            output.Write(now - _start);
            output.Write(Time.timeAsDouble - _simulationStart);
            output.Write(VrZoomController.Magnification);
            output.Write(aircraft.radarAlt);
            Pose(output, aircraft.transform.GlobalPosition().AsVector3(), aircraft.transform.rotation);
            Pose(output, body.GlobalPosition().AsVector3(), body.rotation);
            Pose(output, NOVRHeadsetData.Translation, NOVRHeadsetData.Rotation);
            var inverse = Quaternion.Inverse(body.rotation);
            Pose(output, inverse * (view.position - body.position), inverse * view.rotation);
            if (now >= _nextFlush)
            {
                output.Flush();
                _nextFlush = now + 1;
            }
            if (first) File.Delete(ArmFile);
        }
        catch (Exception e)
        {
            Debug.LogError($"[NOVR] Flight recording stopped: {e}");
            enabled = false;
        }
    }

    private static void Pose(BinaryWriter output, Vector3 p, Quaternion q)
    {
        output.Write(p.x);
        output.Write(p.y);
        output.Write(p.z);
        output.Write(q.x);
        output.Write(q.y);
        output.Write(q.z);
        output.Write(q.w);
    }
}
