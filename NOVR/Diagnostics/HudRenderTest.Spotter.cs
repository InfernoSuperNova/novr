using System;
using System.Collections;
using System.IO;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using HarmonyLib;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // A cut jumps between unrelated velocities. Offline camera cuts cannot
    // apply that apparent acceleration to the pilot of the recorded flight.
    private static bool IgnoreReplayGSpike() => false;

    private IEnumerator RenderSpotter(ReplayDriver driver, Camera scene)
    {
        new Harmony("novr.diagnostics.spotter").Patch(AccessTools.Method(typeof(Pilot), "TakeGForceDamage"),
            prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(IgnoreReplayGSpike)));
        var skinPath = Path.Combine(_output, "spotter.bundle");
        if (File.Exists(skinPath))
        {
            var bundle = AssetBundle.LoadFromFile(skinPath);
            var skin = bundle.LoadAllAssets<LiveryData>()[0];
            GameManager.GetLocalAircraft(out var aircraft);
            var livery = AccessTools.Field(typeof(Aircraft), "liveryBehaviour").GetValue(aircraft);
            AccessTools.Method(typeof(LiveryBehaviour), "SetLivery").Invoke(livery, new object[] { skin });
            File.WriteAllText(Path.Combine(_output, "skin.txt"), skin.name);
            bundle.Unload(false);
        }
        var manager = SceneSingleton<CameraStateManager>.i;
        manager.SwitchState(manager.orbitState);
        yield return null;
        foreach (var canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
            if (canvas.isRootCanvas) canvas.enabled = false;
        foreach (var source in FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (source.outputAudioMixerGroup?.name is "Music" or "Interface" || source.clip?.name == "windnoise2")
                source.mute = true;
        // DetailRenderer can run before the last camera update. Give its GPU
        // culler a wider, non-rendering camera driven directly by the capture.
        driver.DetailView = new GameObject("Spotter foliage bounds", typeof(Camera)).GetComponent<Camera>();
        driver.DetailView.CopyFrom(scene);
        driver.DetailView.enabled = false;
        driver.DetailView.ResetProjectionMatrix();
        driver.DetailView.fieldOfView = 78f;
        var details = NuclearOption.Effects.DetailRenderer.i;
        if (details) AccessTools.Field(details.GetType(), "camera").SetValue(details, driver.DetailView);
        Cursor.visible = false;
        _benchmark = true;
        var fps = Environment.GetEnvironmentVariable("NOVR_SPOTTER_120") == "1" ? 120 : 60;
        Time.captureFramerate = fps;
        Time.fixedDeltaTime = 1f / fps;
        _replaySound = true;
        AudioListener.volume = 1;
        if (!AudioRenderer.Start()) throw new InvalidOperationException("Audio renderer unavailable");
        using var sound = File.Create(Path.Combine(_output, "sound.f32"));
        var end = new WaitForEndOfFrame();
        using var video = new ReplayVideo(int.Parse(Environment.GetEnvironmentVariable("NOVR_REPLAY_PORT")));
        for (var i = -120; i < driver.Count; i++)
        {
            driver.Index = Math.Max(0,i);
            yield return null;
            yield return end;
            using var buffer = new NativeArray<float>(AudioRenderer.GetSampleCountForCaptureFrame() * 2, Allocator.Temp);
            if (!AudioRenderer.Render(buffer)) throw new InvalidOperationException("Audio capture failed");
            if (i == -5 || (i % 12 == 0 && i >= fps * 5 && i <= fps * 7))
                foreach (var source in FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (source.isPlaying) File.AppendAllText(Path.Combine(_output,"sources.txt"), $"{i} {source.pitch} {source.mute} {source.name} {source.clip?.name} {source.outputAudioMixerGroup?.name} {source.volume} {source.dopplerLevel}\n");
            if (i < 0) continue;
            var data = buffer.Reinterpret<byte>(4).ToArray();
            sound.Write(data,0,data.Length);
            video.Capture();
            if (i % 60 == 0) File.AppendAllText(Path.Combine(_output,"frames.txt"), $"{i} {scene.transform.GlobalPosition().AsVector3()} {scene.fieldOfView} {manager.currentState}\n");
        }
        AudioRenderer.Stop();
        Finish(true, "Spotter capture complete");
    }
}
