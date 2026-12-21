using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

// Prime the world's existing MSAA attachment with the same detailed
// terrain geometry. The regular forward pass still shades it per eye.
internal sealed class TerrainDepth
{
    private readonly List<(MeshRenderer tile,Material material,int pass)> _tiles = new();
    internal static TerrainDepth? Active;
    internal static int Views;
    internal static int Candidates, Submitted;
    internal static bool SkipCullingForTest;
    private readonly Vector4[] _sides = new Vector4[4];
    private int _frame = -1, _eyes;
    internal bool BothEyes => _frame == Time.frameCount && _eyes == 3;
    internal int Count => _tiles.Count;

    internal void Clear()
    {
        if (Active == this) Active = null;
        _tiles.Clear();
    }

    internal void Add(MeshRenderer tile, Material material)
    {
        int pass = material.FindPass("DepthOnly");
        if (pass >= 0 && material.renderQueue == 2499 && material.GetShaderPassEnabled("DepthOnly") &&
            material.shader.name == "Shader Graphs/TerrainShader2")
            _tiles.Add((tile,material,pass));
    }

    internal void Draw(RasterCommandBuffer cmd, UniversalCameraData data)
    {
        var camera = data.camera;
        if (camera != APIBus.MainCamera || data.renderType != CameraRenderType.Base ||
            camera.targetTexture || CameraStateManager.cameraMode != CameraMode.cockpit ||
            (camera.cullingMask & (1<<6)) == 0 || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            return;
        if (_frame != Time.frameCount)
        {
            _frame = Time.frameCount;
            _eyes = 0;
            // Reject the whole pair if a tile can no longer draw its matching colour.
            foreach (var (r,m,_) in _tiles)
                if (!r || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy ||
                    r.gameObject.layer != 6 || !m || r.sharedMaterial != m)
                {
                    Clear();
                    return;
                }
        }
        // DrawRenderer bypasses the normal renderer-list cull. Use this
        // eye's actual projection, including any off-axis headset shift.
        // Rejecting a tile here can only remove its optional depth draw.
        if (!SkipCullingForTest)
        {
            // Clip x and y against +/-w. Leave the near and far planes
            // to the GPU so reversed depth and infinite projections agree.
            var vp = data.GetProjectionMatrix() * data.GetViewMatrix();
            var w = vp.GetRow(3);
            _sides[0] = w + vp.GetRow(0);
            _sides[1] = w - vp.GetRow(0);
            _sides[2] = w + vp.GetRow(1);
            _sides[3] = w - vp.GetRow(1);
        }
        Candidates += _tiles.Count;
        foreach (var (r,m,pass) in _tiles)
        {
            if (!SkipCullingForTest)
            {
                var bounds = r.bounds;
                bounds.Expand(2f);
                if (Outside(bounds)) continue;
            }
            cmd.DrawRenderer(r,m,0,pass);
            Submitted++;
        }
        _eyes |= 1 << data.xr.multipassId;
        Views++;
    }

    private bool Outside(Bounds bounds)
    {
        var c = bounds.center;
        var e = bounds.extents;
        foreach (var p in _sides)
        {
            // Reject only when even the most positive corner lies outside.
            float radius = Mathf.Abs(p.x)*e.x + Mathf.Abs(p.y)*e.y + Mathf.Abs(p.z)*e.z;
            if (p.x*c.x + p.y*c.y + p.z*c.z + p.w < -radius) return true;
        }
        return false;
    }
}
