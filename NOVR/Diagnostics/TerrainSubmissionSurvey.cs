using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using NOVR.VrCamera;

namespace NOVR.Diagnostics;

// Diagnostic only. Bound the cost of submitting cached terrain by omitting
// its renderers in ABBA blocks. No gameplay or collider changes.
internal sealed class TerrainSubmissionSurvey : IDisposable
{
    private readonly List<MeshRenderer> _far = new();
    private readonly TerrainColourCache _cache;
    private readonly int _switches;
    private bool _hidden;

    internal TerrainSubmissionSurvey(TerrainColourCache cache)
    {
        _cache = cache;
        _switches = cache.Switches;
        foreach (var r in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (r.name == "NOVR terrain tile" && r.enabled && !r.forceRenderingOff &&
                r.sharedMaterial.shader.name == "Universal Render Pipeline/Lit") _far.Add(r);
        if (_far.Count != cache.FarCount || _far.Count == 0)
            throw new InvalidOperationException("Expected cached terrain tiles");
    }

    internal void Select(int frame)
    {
        bool hidden = frame / 24 % 4 is 1 or 2;
        if (hidden == _hidden) return;
        _hidden = hidden;
        foreach (var r in _far) r.forceRenderingOff = hidden;
    }

    internal void Save(string directory, int count)
    {
        if (_cache.Switches != _switches || _cache.FarCount != _far.Count)
            throw new InvalidOperationException("Terrain changed during submission probe");
        File.WriteAllText(Path.Combine(directory, "submission.txt"), $"frames={count} far={_far.Count} block=24");
    }

    public void Dispose()
    {
        if (_hidden) foreach (var r in _far) if (r) r.forceRenderingOff = false;
        _hidden = false;
    }
}
