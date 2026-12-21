using System;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace NOVR.VrCamera;

// TerrainTileSet creates a single submesh per terrain tile. Unity draws
// that submesh once per matching material pass. Keep the original shader
// for colour and shadows, and sample the tile normal map for SSAO.
internal sealed class TerrainNormals : IDisposable
{
    internal readonly Material[] Split;
    internal readonly Material[] Near;
    internal readonly Material[] Far;

    internal TerrainNormals(Material near, Material far)
    {
        Near = new[]{near};
        Far = new[]{far};
        Split = new Material[2];
        try
        {
            Split[0] = new Material(near);
            Split[1] = new Material(far);
            Configure(Split[0], false);
            Configure(Split[1], true);
        }
        catch { Dispose(); throw; }
    }

    private static void Configure(Material mat, bool normalsOnly)
    {
        var tag = new ShaderTagId("LightMode");
        var found = false;
        var forward = false;
        for (int i=0; i<mat.passCount; i++)
        {
            string mode = mat.shader.FindPassTagValue(i, tag).name;
            if (string.IsNullOrEmpty(mode)) mode = "SRPDefaultUnlit";
            bool normal = mode is "DepthNormals" or "DepthNormalsOnly";
            found |= normal;
            forward |= mode is "UniversalForward" or "UniversalForwardOnly";
            if (normalsOnly || normal) mat.SetShaderPassEnabled(mode,normal && normalsOnly);
            if (mat.GetShaderPassEnabled(mode) && normal != normalsOnly)
                throw new InvalidOperationException($"Unexpected enabled terrain pass {mode}");
        }
        if (!found || !forward) throw new InvalidOperationException($"Missing normal or forward pass on {mat.shader.name}");
    }

    public void Dispose()
    {
        foreach (var m in Split) if (m) Object.Destroy(m);
    }
}
