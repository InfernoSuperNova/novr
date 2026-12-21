using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.VrCamera;

internal sealed partial class TerrainColourCache
{
    private bool _rangeTrial;

    internal bool SurveyRange(Camera camera, bool cheap, bool apply)
    {
        if (apply)
        {
            _rangeTrial = cheap;
            _nextUpdate = 0;
            return true;
        }
        if (!VerifyNormals(true) || _rangeTrial != cheap || Depth.Count != _tiles.Count-FarCount)
            return false;
        // Sample inside the annulus, away from both hysteresis bands.
        int affected = 0;
        var eye = camera.transform.position;
        foreach (var (r,_,far) in _tiles)
        {
            float d = r.bounds.SqrDistance(eye);
            if (d < 2700f*2700f || d > 9700f*9700f) continue;
            if ((r.sharedMaterial == far) != cheap) return false;
            affected++;
        }
        return affected > 0;
    }

    internal bool SurveyBump(bool disable, bool apply)
    {
        if (!VerifyNormals(true) || _normals.Count != 16) return false;
        foreach (var pair in _normals.Values)
        {
            var normal = pair.Split[1];
            if (!pair.Far[0].IsKeywordEnabled("_NORMALMAP") || normal == pair.Far[0]) return false;
            if (apply)
            {
                if (disable) normal.DisableKeyword("_NORMALMAP");
                else normal.EnableKeyword("_NORMALMAP");
            }
            if (normal.IsKeywordEnabled("_NORMALMAP") == disable) return false;
        }
        return true;
    }

    // Diagnostic only. Swap the forward pass between the two existing
    // material slots without touching either depth pass or the mesh.
    internal bool SurveyForward(bool cheap, bool apply)
    {
        if (!VerifyNormals(true) || _normals.Count != 16) return false;
        var tag = new ShaderTagId("LightMode");
        foreach (var pair in _normals.Values)
        for (int slot=0;slot<2;slot++)
        {
            var mat = pair.Split[slot];
            bool enabled = cheap == (slot == 1);
            int found = 0;
            for (int i=0;i<mat.passCount;i++)
            {
                string mode = mat.shader.FindPassTagValue(i,tag).name;
                if (mode is not ("UniversalForward" or "UniversalForwardOnly")) continue;
                if (apply) mat.SetShaderPassEnabled(mode,enabled);
                if (mat.GetShaderPassEnabled(mode) != enabled) return false;
                found++;
            }
            if (found != 1) return false;
        }
        return true;
    }

    internal bool VerifyNormals(bool expected)
    {
        if (UsingNormals != expected || _tiles.Count != 558) return false;
        var check = new List<Material>(2);
        int distant = 0;
        foreach (var (r,near,far) in _tiles)
        {
            r.GetSharedMaterials(check);
            if (check.Count == 1 && check[0] == far) distant++;
            else if (!expected)
            {
                if (check.Count != 1 || check[0] != near) return false;
            }
            else
            {
                var split = _normals[near].Split;
                if (check.Count != 2 || check[0] != split[0] || check[1] != split[1]) return false;
            }
        }
        return distant == FarCount && distant < _tiles.Count;
    }
}
