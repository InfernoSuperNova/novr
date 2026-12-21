using System;
using System.Collections.Generic;
using UnityEngine;

namespace NOVR.Diagnostics;

// Isolated player only. Texture sampler state can also affect other users of these assets.
internal sealed class TerrainFilterSurvey : IDisposable
{
    private readonly Dictionary<Texture2D,int> _original = new();
    internal int Count => _original.Count;

    internal TerrainFilterSurvey(IEnumerable<Material> sources, string mode)
    {
        if (QualitySettings.anisotropicFiltering != AnisotropicFiltering.ForceEnable)
            throw new InvalidOperationException("Expected forced anisotropic filtering");
        foreach (var material in sources)
        foreach (var key in material.GetTexturePropertyNames())
        {
            if (material.GetTexture(key) is not Texture2D texture || texture.mipmapCount < 2) continue;
            bool micro = key.Contains("_micro_"), macro = key.Contains("_macro_");
            bool selected = mode switch
            {
                "micro" => micro,
                "macro" => macro,
                "detail" => micro || macro,
                "noise" => texture.name == "ColorNoise",
                "all" => true,
                _ => throw new InvalidOperationException("Unknown terrain filtering trial")
            };
            if (selected && texture.anisoLevel > 0) _original[texture] = texture.anisoLevel;
        }
        if (Count == 0) throw new InvalidOperationException("No terrain filter candidates");
    }

    internal void Select(bool reduced)
    {
        foreach (var pair in _original)
            pair.Key.anisoLevel = reduced ? 0 : pair.Value;
        Verify(reduced);
    }

    internal void Verify(bool reduced)
    {
        foreach (var pair in _original)
            if (!pair.Key || pair.Key.anisoLevel != (reduced ? 0 : pair.Value))
                throw new InvalidOperationException("Unexpected terrain sampler state");
    }

    public void Dispose()
    {
        foreach (var pair in _original)
            if (pair.Key) pair.Key.anisoLevel = pair.Value;
    }
}
