using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine.LowLevel;

namespace NOVR.Diagnostics;

// Isolated flight only. Observe native stages without replacing any of
// their update functions or the fixed-step loop condition.
internal sealed class PlayerLoopSurvey : IDisposable
{
    private readonly PlayerLoopSystem _prior;
    private readonly List<string> _labels = new() { "Boundary", "BeforeRenderCallbacks" };
    private readonly (long time, int label)[] _events = new (long,int)[
        Environment.GetEnvironmentVariable("NOVR_SUSTAINED") == "1" ? 1310720 : 262144];
    private int _count;
    private bool _active;

    internal PlayerLoopSurvey()
    {
        _prior = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoop.SetPlayerLoop(Instrument(_prior));
        UnityEngine.Application.onBeforeRender += BeforeCallbacks;
        UnityEngine.Application.onBeforeRender += AfterCallbacks;
    }

    [UnityEngine.BeforeRenderOrder(int.MinValue)]
    private void BeforeCallbacks() { if (_active) Mark(1); }
    [UnityEngine.BeforeRenderOrder(int.MaxValue)]
    private void AfterCallbacks() { if (_active) Mark(-1); }

    private PlayerLoopSystem Instrument(PlayerLoopSystem parent)
    {
        if (parent.subSystemList == null) return parent;
        // Isolated timing experiment. Keep native layout and canvas update
        // adjacent. Do not mutate _prior, which owns the restoration arrays.
        if (parent.type?.Name == "PostLateUpdate" &&
            Environment.GetEnvironmentVariable("NOVR_TEST_EARLY_CANVAS") == "1")
        {
            var list = new List<PlayerLoopSystem>(parent.subSystemList);
            int wait = list.FindIndex(s => s.type?.Name == "PlayerSendFrameStarted");
            int layout = list.FindIndex(s => s.type?.Name == "UpdateRectTransform");
            int canvas = list.FindIndex(s => s.type?.Name == "PlayerUpdateCanvases");
            if (wait < 0 || layout <= wait || canvas != layout+1)
                throw new InvalidOperationException("Unexpected canvas stage order");
            var pair = list.GetRange(layout,2);
            list.RemoveRange(layout,2);
            list.InsertRange(wait,pair);
            parent.subSystemList = list.ToArray();
        }
        var children = new List<PlayerLoopSystem>();
        foreach (var child in parent.subSystemList)
        {
            var name = child.type?.Name;
            if (name == "PlayerSendFrameStarted" && Environment.GetEnvironmentVariable("NOVR_TEST_EARLY_CANVAS") == "prebuild")
            {
                int prebuild = _labels.Count;
                _labels.Add("CanvasPrebuild");
                children.Add(Marker(prebuild));
                children.Add(new PlayerLoopSystem
                {
                    type = typeof(PlayerLoopSurvey),
                    updateDelegate = UnityEngine.Canvas.ForceUpdateCanvases
                });
                children.Add(Marker(-prebuild));
            }
            if (name != null && (parent.type?.Name is "PreLateUpdate" or "PostLateUpdate"
                || name is "WaitForLastPresentationAndUpdateTime" or "ScriptRunBehaviourFixedUpdate"
                or "PhysicsFixedUpdate" or "ScriptRunDelayedFixedFrameRate" or "ScriptRunBehaviourUpdate"
                or "ScriptRunBehaviourLateUpdate" or "ScriptRunDelayedTasks" or "PhysicsUpdate"
                or "XRUpdate" or "XREarlyUpdate" or "XRPostLateUpdate" or "UpdateAllRenderers"
                or "UpdateAllSkinnedMeshes" or "PlayerUpdateCanvases" or "FinishFrameRendering"
                or "PresentAfterDraw" or "PlayerSendFrameComplete" or "PlayerSendFramePostPresent"
                or "UpdateResolution" or "UpdateVideo" or "UpdateAudio" or "UpdateInputManager"))
            {
                int id = _labels.Count;
                _labels.Add(name);
                children.Add(Marker(id));
                children.Add(child);
                children.Add(Marker(-id));
            }
            else children.Add(Instrument(child));
        }
        parent.subSystemList = children.ToArray();
        return parent;
    }

    private PlayerLoopSystem Marker(int id) => new()
    {
        type = typeof(PlayerLoopSurvey),
        updateDelegate = () => { if (_active) Mark(id); }
    };

    private void Mark(int id)
    {
        if (_count < _events.Length) _events[_count++] = (Stopwatch.GetTimestamp(),id);
    }

    internal void Boundary()
    {
        _active = true;
        Mark(0);
    }

    internal void Save(string directory)
    {
        _active = false;
        if (_count == _events.Length) throw new InvalidOperationException("Player loop buffer full");
        using var log = File.CreateText(Path.Combine(directory,"loop.csv"));
        log.WriteLine("elapsed_ns,stage,edge");
        for (int i=0;i<_count;i++)
        {
            var (stamp,label) = _events[i];
            long ns = (long)((stamp-_events[0].time)*(1e9/Stopwatch.Frequency));
            log.WriteLine($"{ns},{_labels[Math.Abs(label)]},{Math.Sign(label)}");
        }
    }

    public void Dispose()
    {
        _active = false;
        UnityEngine.Application.onBeforeRender -= BeforeCallbacks;
        UnityEngine.Application.onBeforeRender -= AfterCallbacks;
        PlayerLoop.SetPlayerLoop(_prior);
    }
}
