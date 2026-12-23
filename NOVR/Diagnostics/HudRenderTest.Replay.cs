using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.Patches.HUD;
using NOVR.VrUi;
using NOVR.VrUi.SpecialBehavior;
using NuclearOption.PhysicalHUD;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private static bool ReplayMode => Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-replay";
    private bool _replaySound;
    private const int ReplayRate = 90;
    private const int WarmupFrames = 6 * ReplayRate;
    private const int RollFrames = 5 * ReplayRate;
    private const int TailFrames = 15 * ReplayRate;

    // The recorded sortie was at full throttle. The offline desktop input
    // loop otherwise resets it to the spawn setting before instrument refresh.
    private static void ReplayThrottle(ControlInputs ___inputs) => ___inputs.throttle = 1f;

    // The recorded Q-4D flew empty. Only the private replay spawn uses this override.
    private static void EmptyReplayLoadout(NuclearOption.SavedMission.Loadout __result)
    {
        var slots = __result.mounts;
        for (var i = 0; i < slots.Count; ++i)
            slots[i] = NuclearOption.SavedMission.Loadout.Mount.Empty;
    }

    private IEnumerator RenderFlight(Aircraft aircraft, Camera scene)
    {
        var path = Path.Combine(_output, "replay.bin");
        var log = Path.Combine(_output, "replay.txt");
        void Note(string line) => File.AppendAllText(log, line + "\n");
        var driver = gameObject.AddComponent<ReplayDriver>();
        QualitySettings.SetQualityLevel(QualitySettings.names.Length - 1, true);
        aircraft.onDisableUnit += _ => Note(Environment.StackTrace);
        // This process exits after capture. Drive the pose instead of letting a
        // second physics simulation displace the aircraft and its cockpit.
        Physics.simulationMode = SimulationMode.Script;
        driver.Init(aircraft, scene, path);
        var flight = SceneSingleton<FlightHud>.i;
        var mode = SceneSingleton<HUDModeManager>.i;
        var hud = new GameObject("Replay HUD", typeof(Camera)).GetComponent<Camera>();
        hud.CopyFrom(scene);
        hud.enabled = false;
        hud.nearClipPlane = .01f;
        hud.farClipPlane = 10000;
        hud.cullingMask = 1 << (int)LayerHelper.GetVrUiLayer();
        var clipped = new GameObject("Replay clipped HUD", typeof(Camera)).GetComponent<Camera>();
        clipped.CopyFrom(hud);
        clipped.enabled = false;
        clipped.cullingMask = 1 << (int)LayerHelper.GetVrUiClippedHudLayer();
        APIBus.SyntheticSceneCamera = scene;
        APIBus.SyntheticHudCamera = hud;
        driver.Hud = hud;
        driver.Clipped = clipped;
        var harmony = new Harmony("novr.diagnostics.replay");
        harmony.Patch(AccessTools.Method(typeof(ThrottleGauge), "Refresh"),
            prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(ReplayThrottle)));
        PatchLoader.ApplyForTypes(harmony, typeof(FlightHudPatch));
        mode.SetMode(HUDMode.LegacyCanvas);
        flight.gameObject.AddComponent<NOVRFlightHudBehavior>();
        if (SceneSingleton<global::DynamicMap>.i is { } map && map.maximizedMapCanvas != null)
            AttachMapBehaviors(map, map.maximizedMapCanvas, true);
        var stack = scene.GetUniversalAdditionalCameraData().cameraStack;
        void Draw(ScriptableRenderContext context, Camera anchor)
        {
            var last = scene;
            foreach (var item in stack) if (item && item.isActiveAndEnabled) last = item;
            if (anchor != last) return;
            ScriptableRenderContext.EmitGeometryForCamera(hud);
            ScriptableRenderContext.EmitGeometryForCamera(clipped);
            HudLayerRendering.EnqueueDiagnosticPass(context, anchor, hud, _ => { }, clipped);
        }
        RenderPipelineManager.beginCameraRendering += Draw;
        var area = FindFirstObjectByType<MusicArea>();
        if (!area) throw new InvalidOperationException("Missing canyon music area");
        var vignette = (GameObject)AccessTools.Field(typeof(FlightHud), "pixelVignette").GetValue(flight);
        if (vignette) vignette.SetActive(false);
        foreach (var canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
        {
            if (!canvas.isRootCanvas || canvas.renderMode == RenderMode.WorldSpace) continue;
            Note($"Hiding desktop canvas {canvas.name}");
            canvas.enabled = false;
        }
        Cursor.visible = false;
        Note($"start {aircraft.name} {scene.name} area={area} q={QualitySettings.GetQualityLevel()} {Screen.width}x{Screen.height} {AudioSettings.outputSampleRate} {AudioSettings.speakerMode} stack={string.Join(",", stack.ConvertAll(x => x.name))}");
        _benchmark = true;
        Time.captureFramerate = ReplayRate;
        Time.fixedDeltaTime = 1f / ReplayRate;
        _replaySound = true;
        AudioListener.volume = 1;
        var audio = AudioRenderer.Start();
        Note($"AudioRenderer={audio}");
        using var sound = File.Create(Path.Combine(_output, "sound.f32"));
        var end = new WaitForEndOfFrame();
        var count = int.TryParse(Environment.GetEnvironmentVariable("NOVR_REPLAY_FRAMES"), out var frames) ? frames : driver.Count - WarmupFrames;
        var music = (AudioSource)AccessTools.Field(typeof(MusicArea), "musicSource").GetValue(area);
        var overlap = AccessTools.FieldRefAccess<MusicArea, int>("overlapCount");
        if (count <= 0 || count > driver.Count - WarmupFrames)
            throw new InvalidDataException("Invalid replay duration");
        var inside = false;
        var capture = int.TryParse(Environment.GetEnvironmentVariable("NOVR_REPLAY_PORT"), out var port);
        const int segment = ReplayRate * 60;
        ReplayVideo? video = null;
        for (var frame = -WarmupFrames; frame < count; frame++)
        {
            driver.Index = frame + WarmupFrames;
            if (frame == RollFrames || frame == driver.Count - WarmupFrames - TailFrames)
                area!.SendMessage(frame == RollFrames ? "OnTriggerEnter" : "OnTriggerExit", aircraft.GetComponent<Collider>());
            yield return null;
            yield return end;
            if (audio)
            {
                int samples = AudioRenderer.GetSampleCountForCaptureFrame();
                using var buffer = new NativeArray<float>(samples * 2, Allocator.Temp);
                if (!AudioRenderer.Render(buffer)) throw new InvalidOperationException("Audio capture failed");
                if (frame >= 0)
                {
                    var bytes = buffer.Reinterpret<byte>(4).ToArray();
                    sound.Write(bytes, 0, bytes.Length);
                }
            }
            if (frame % 90 == 0 || (area && inside != (overlap(area) > 0)))
            {
                inside = area && (overlap(area) > 0);
                if (Environment.GetEnvironmentVariable("NOVR_MUSIC_TRACE") == "1") Note($"{frame} {MusicProbe.Snapshot()}");
                Note($"{frame} {aircraft.transform.GlobalPosition().AsVector3()} v={aircraft.speed:F1} radar={aircraft.radarAlt:F1} g={aircraft.gForce:F1} body={aircraft.cockpit.transform.GlobalPosition().AsVector3()} gear={aircraft.gearState} inside={inside} disabled={aircraft.disabled} cam={scene.transform.GlobalPosition().AsVector3()} fov={scene.fieldOfView} audio={AudioListener.volume} music={music.isPlaying}:{music.volume:F3} fuel={aircraft.GetFuelLevel():F4} throttle={driver.Throttle}");
            }
            if (aircraft.disabled || !audio) throw new InvalidOperationException("Invalid replay state");
            if (frame >= 0 && capture)
            {
                if (frame % segment == 0)
                {
                    video?.Dispose();
                    video = new ReplayVideo(port + frame / segment);
                }
                video!.Capture();
            }
            if (frame >= 0 && (frame == 0 || frame == 720 || frame % 2700 == 0)) SaveMissionFrame($"replay-{frame}");
        }
        video?.Dispose();
        if (audio) AudioRenderer.Stop();
        RenderPipelineManager.beginCameraRendering -= Draw;
        Finish(true, "Replay complete");
    }
}

[DefaultExecutionOrder(100)]
internal sealed class ReplayDriver : MonoBehaviour
{
    private struct Sample
    {
        public Vector3 Position, Velocity, Cockpit, Head;
        public Quaternion Rotation, Body, Look;
    }
    private Sample[] _samples = null!;
    private Aircraft _aircraft = null!;
    private Camera _scene = null!;
    internal Camera Hud = null!, Clipped = null!;
    internal int Index;
    internal float Throttle => _inputs.throttle;
    internal int Count => _samples.Length;
    private ControlInputs _inputs = null!;
    private (Rigidbody body, Vector3 pos, Quaternion rotation)[] _bodies = null!;

    internal void Init(Aircraft aircraft, Camera scene, string path)
    {
        _aircraft = aircraft;
        _scene = scene;
        _inputs = (ControlInputs)AccessTools.Field(typeof(Aircraft), "controlInputs").GetValue(aircraft);
        using var reader = new BinaryReader(File.OpenRead(path));
        // prepare-replay.py writes 24 little-endian floats for each frame.
        const int stride = 24 * sizeof(float);
        if (reader.BaseStream.Length % stride != 0 || reader.BaseStream.Length == 0)
            throw new InvalidDataException("Incomplete replay frame");
        _samples = new Sample[reader.BaseStream.Length / stride];
        Vector3 V() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        Quaternion Q() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        for (var i = 0; i < Count; i++)
            _samples[i] = new Sample { Position = V(), Rotation = Q(), Velocity = V(), Cockpit = V(), Body = Q(), Head = V(), Look = Q() };
        var inv = Quaternion.Inverse(aircraft.transform.rotation);
        var bodies = aircraft.GetComponentsInChildren<Rigidbody>().Concat(aircraft.partLookup.Where(part => part && part.rb).Select(part => part.rb)).Distinct().ToArray();
        Debug.Log("[Replay] Bodies " + string.Join(",", bodies.Select(b => b.name)) + " cockpit=" + aircraft.cockpit.rb.name);
        _bodies = Array.ConvertAll(bodies, b =>
        {
            b.interpolation = RigidbodyInterpolation.None;
            return (b, inv * (b.transform.position - aircraft.transform.position), inv * b.transform.rotation);
        });
    }

    private static Vector3 Local(Vector3 p) => new GlobalPosition(p.x, p.y, p.z).ToLocalPosition();
    private void FixedUpdate() => Place();
    private void Update() => Place();
    private void Place()
    {
        var s = _samples[Index];
        var p = Local(s.Position);
        _inputs.throttle = 1;
        // Seed both velocity histories so the warp from spawn is not an acceleration.
        if (Index < 2)
        {
            _aircraft.velocityPrev = s.Velocity;
            foreach (var pilot in FindObjectsByType<Pilot>(FindObjectsSortMode.None))
                if (pilot.aircraft == _aircraft) pilot.velocityPrev = s.Velocity;
        }
        foreach (var (body, offset, rotation) in _bodies)
        {
            if (!body) continue;
            body.transform.SetPositionAndRotation(p + s.Rotation * offset, s.Rotation * rotation);
            body.position = p + s.Rotation * offset;
            body.rotation = s.Rotation * rotation;
            if (body.isKinematic) continue;
            body.linearVelocity = s.Velocity;
            body.angularVelocity = Vector3.zero;
        }
    }
    private void LateUpdate()
    {
        var s = _samples[Index];
        _scene.transform.SetPositionAndRotation(Local(s.Cockpit) + s.Body * s.Head, s.Body * s.Look);
        _scene.fieldOfView = 68;
        foreach (var c in _scene.GetUniversalAdditionalCameraData().cameraStack) if (c) c.fieldOfView = 68;
        Hud.transform.SetPositionAndRotation(Vector3.zero, s.Look);
        Clipped.transform.SetPositionAndRotation(Vector3.zero, s.Look);
        Hud.fieldOfView = Clipped.fieldOfView = 68;
    }
}
