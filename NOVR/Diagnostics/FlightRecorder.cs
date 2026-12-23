using System;
using System.IO;
using NOVR.VrCamera;
using NuclearOption.SavedMission;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace NOVR.Diagnostics;

// One file per sortie for the armed game session.
internal sealed class FlightRecorder : MonoBehaviour
{
    private static string ArmFile => Path.Combine(BepInEx.Paths.ConfigPath, "novr-record-next");
    private Aircraft? _aircraft;
    private BinaryWriter? _writer;
    private bool _consumedFlag;
    private int _frame = -1;
    private double _start, _simulationStart, _nextFlush;

    internal static void AttachIfArmed(GameObject core)
    {
        if (File.Exists(ArmFile)) core.AddComponent<FlightRecorder>();
    }

    private void OnEnable()
    {
        Debug.Log("[NOVR] Flight recorder armed for all cockpit flights this session.");
        RenderPipelineManager.beginCameraRendering += Record;
    }

    private void OnDisable()
    {
        RenderPipelineManager.beginCameraRendering -= Record;
        CloseSortie();
    }

    private void CloseSortie()
    {
        try { _writer?.Dispose(); }
        catch (Exception e) { Debug.LogError($"[NOVR] Flight recording close failed: {e}"); }
        _writer = null;
        _aircraft = null;
        _nextFlush = 0;
        _frame = -1;
    }

    private void Update()
    {
        if (_writer != null && (!_aircraft || _aircraft.disabled ||
            !GameManager.GetLocalAircraft(out var current) || current != _aircraft))
            CloseSortie();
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
            var inputs = aircraft.GetInputs();
            if (inputs == null) return;
            // An aircraft swap can happen between Update and the camera callback.
            if (_writer != null && _aircraft != aircraft) CloseSortie();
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
                _writer.Write("NOVRflight2");
                _writer.Write(Application.version);
                _writer.Write(Core.ResolveAircraftId(aircraft) ?? aircraft.name);
                _writer.Write(MissionManager.CurrentMission?.Name ?? "");
                _writer.Write(MissionManager.CurrentMission?.MapKey.ToString() ?? "");
                WriteInitialLoad(_writer, aircraft);
                Debug.Log($"[NOVR] Recording flight to {path}");
            }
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
            output.Write(aircraft.GetFuelLevel());
            output.Write(inputs.throttle);
            if (now >= _nextFlush)
            {
                output.Flush();
                _nextFlush = now + 1;
            }
            // A flag created later in this session belongs to the next launch.
            if (!_consumedFlag)
            {
                File.Delete(ArmFile);
                _consumedFlag = true;
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[NOVR] Flight recording stopped: {e}");
            enabled = false;
        }
    }

    // Spawn settings, distinct from the live tank fraction at cockpit entry.
    private static void WriteInitialLoad(BinaryWriter output, Aircraft aircraft)
    {
        output.Write(aircraft.fuelLevel);
        var slots = aircraft.loadout?.mounts;
        // Preserve missing loadout, zero slots and individual empty slots separately.
        output.Write(slots?.Count ?? -1);
        if (slots == null) return;
        foreach (var slot in slots)
        {
            var mount = slot.WeaponMount;
            output.Write(mount ? mount.name : "");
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
