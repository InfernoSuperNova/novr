using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace NOVR.Diagnostics;

// Read-only. The area track can play while the adaptive layers are silent.
internal sealed class MusicProbe : MonoBehaviour
{
    internal static void AttachIfArmed(GameObject host)
    {
        if (Environment.GetEnvironmentVariable("NOVR_MUSIC_TRACE") == "1")
            host.AddComponent<MusicProbe>();
    }

    private void Start()
    {
        AudioSettings.OnAudioConfigurationChanged += OnAudioChanged;
        new Harmony("novr.music.trace").Patch(AccessTools.Method(typeof(DynamicMusic), "StartSources"),
            postfix: new HarmonyMethod(typeof(MusicProbe), nameof(Scheduled)));
        InvokeRepeating(nameof(Sample), 1f, 2f);
    }

    private void OnDestroy() => AudioSettings.OnAudioConfigurationChanged -= OnAudioChanged;
    private static void OnAudioChanged(bool device) => Debug.Log($"[NOVR Music] Audio change {device} {AudioSettings.dspTime}");
    private static void Scheduled() => Debug.Log("[NOVR Music] scheduled " + Snapshot());

    private void Sample()
    {
        try { Debug.Log("[NOVR Music] " + Snapshot()); }
        catch (Exception ex)
        {
            CancelInvoke(nameof(Sample));
            Debug.LogWarning("[NOVR Music] Trace stopped. " + ex);
        }
    }

    private static object Read(object owner, string field) =>
        AccessTools.Field(owner.GetType(), field).GetValue(owner);

    internal static string Snapshot()
    {
        if (!UnityEngine.Object.FindFirstObjectByType<SoundManager>()) return "loading";
        var sound = SoundManager.i;
        if (!sound) return "sound manager loading";
        var manager = sound.Music;
        if (!manager) return "no manager";
        var text = new StringBuilder();
        text.Append($"dsp={AudioSettings.dspTime:F2} paused={AudioListener.pause} state={GameManager.gameState} area={(bool)(MusicArea)Read(manager, "musicArea")}");
        foreach (var field in new[] { "currentSource", "fadeSource" })
        {
            var source = (AudioSource)Read(manager, field);
            if (source && source.isPlaying) text.Append($" {field}={source.clip?.name}@{source.volume:F3}");
        }
        text.Append($" listener={AudioListener.volume:F2} master={AudioMixerVolume.GetPref(AudioMixerVolume.Master):F2} music={AudioMixerVolume.GetPref(AudioMixerVolume.Music):F2}");
        var music = (DynamicMusic)Read(manager, "dynamicMusic");
        if (!music) return text.Append(" no registered dynamic music").ToString();
        foreach (var key in new[] { "inAircraft", "intensity", "activeLayerIndex", "playing", "resumeTimer" })
            text.Append($" {key}={Read(music, key)}");
        text.Append($" enabled={music.isActiveAndEnabled}");
        foreach (var pair in (Dictionary<AudioClip, AudioSource>)Read(music, "sources"))
        {
            var source = pair.Value;
            if (!source) { text.Append(" missing source"); continue; }
            text.Append($" [{pair.Key.name} playing={source.isPlaying} virtual={source.isVirtual} mute={source.mute} volume={source.volume:F3} sample={source.timeSamples} enabled={source.isActiveAndEnabled} loaded={pair.Key.loadState} spatial={source.spatialBlend:F1} group={source.outputAudioMixerGroup?.name}]");
        }
        return text.ToString();
    }
}
