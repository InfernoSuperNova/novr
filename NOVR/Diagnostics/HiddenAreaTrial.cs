using System;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;
using Object = UnityEngine.Object;

namespace NOVR.Diagnostics;

// Simulated Monado only. The image check independently evaluates the four
// corner triangles. Other runtimes can have completely different masks.
internal sealed class HiddenAreaTrial : IDisposable
{
    private readonly XRDisplaySubsystem _display;
    private readonly float _scale;
    private readonly bool _original;
    private readonly Mesh[] _eyes = new Mesh[2];
    private readonly Material _depth;
    private readonly int _pass;
    private int _frame = -1, _draws;
    internal bool Enabled;
    internal bool Valid => _frame == Time.frameCount && _draws == (Enabled ? 15 : 0);

    internal HiddenAreaTrial()
    {
        if (CockpitOcclusionPatch.Diagnostic != null || Environment.GetEnvironmentVariable("NOVR_SIMULATED_STEAM_LINK") != "1")
            throw new InvalidOperationException("Requires isolated simulated XR");
        _display = VrUi.HudLayerRendering.GetRunningDisplay() ?? throw new InvalidOperationException("Missing display");
        _scale = _display.occlusionMaskScale;
        _original = XRSettings.useOcclusionMesh;
        _depth = new Material(Shader.Find("Universal Render Pipeline/Lit"));
        _depth.SetFloat("_Cull",0);
        _pass = _depth.FindPass("DepthOnly");
        if (_pass < 0) { Object.Destroy(_depth); throw new InvalidOperationException("Missing depth pass"); }
        XRSettings.useOcclusionMesh = true;
        _display.occlusionMaskScale = 1;
    }

    internal void Bind(Camera camera)
    {
        for (int eye=0;eye<2;eye++)
        {
            _display.GetRenderPass(eye,out var pass);
            pass.GetRenderParameter(camera,0,out var data);
            var mesh = data.occlusionMesh;
            if (!mesh || !mesh.isReadable || mesh.vertexCount!=12 || mesh.triangles.Length!=12)
                throw new InvalidOperationException("Unexpected simulated hidden mesh");
            var vertices = mesh.vertices;
            for (int i=0;i<vertices.Length;i++)
            {
                var v = vertices[i];
                if (Mathf.Abs(v.x-.5f)+Mathf.Abs(v.y-.5f)<.8749f)
                    throw new InvalidOperationException("Unexpected hidden corner");
                // Leave a border for sampling in subsequent full-screen passes.
                vertices[i] = new Vector3(.5f+(v.x-.5f)*1.02f,.5f+(v.y-.5f)*1.02f,-.005f);
            }
            _eyes[eye] = new Mesh { vertices=vertices, triangles=mesh.triangles };
        }
        CockpitOcclusionPatch.Diagnostic = Draw;
    }

    private bool Draw(RasterCommandBuffer cmd, UniversalCameraData data)
    {
        bool world = data.camera == APIBus.MainCamera;
        if (!world && data.camera != CockpitPostProcessingPatch.MergedCockpit) return true;
        if (_frame != Time.frameCount) { _frame = Time.frameCount; _draws = 0; }
        if (!Enabled) return true;
        int eye = data.xr.multipassId;
        cmd.SetViewProjectionMatrices(Matrix4x4.identity,Matrix4x4.Ortho(0,1,0,1,0,1));
        cmd.DrawMesh(_eyes[eye],Matrix4x4.identity,_depth,0,_pass);
        cmd.SetViewProjectionMatrices(data.GetViewMatrix(),data.GetProjectionMatrix());
        _draws |= 1 << (eye + (world ? 0 : 2));
        return true;
    }

    public void Dispose()
    {
        CockpitOcclusionPatch.Diagnostic = null;
        XRSettings.useOcclusionMesh = _original;
        _display.occlusionMaskScale = _scale;
        foreach (var mesh in _eyes) if (mesh) Object.Destroy(mesh);
        Object.Destroy(_depth);
    }
}
