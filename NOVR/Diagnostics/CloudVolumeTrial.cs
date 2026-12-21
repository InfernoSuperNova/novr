using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

// Isolated harness experiment. Only the coarse extinction grid is shared.
// Scene depth, reconstruction and the full resolution composite stay per eye.
internal static class CloudVolumeTrial
{
    private sealed class BindData { }
    private static readonly int VolumeId = Shader.PropertyToID("_VC_CloudDepthTexture");
    private static RTHandle? _grid;
    private static int _eye, _leftFrame, _rightFrame;
    private static Matrix4x4 _left;
    private static object? _owner;
    private static Vector3 _position;
    internal static int Pairs { get; private set; }
    internal static bool Active;
    internal static bool Requested { get; private set; }

    internal static void Install(Harmony patch, Type pass)
    {
        Requested = Environment.GetEnvironmentVariable("NOVR_CLOUD_VOLUME") == "1";
        if (!Requested) return;
        _leftFrame = _rightFrame = -1;
        Pairs = 0;
        patch.Patch(AccessTools.Method(pass, "RecordRenderGraph"),
            prefix: new HarmonyMethod(typeof(CloudVolumeTrial), nameof(View)));
        patch.Patch(AccessTools.Method(pass, "RecordCloudDepthPass"),
            prefix: new HarmonyMethod(typeof(CloudVolumeTrial), nameof(Depth)));
    }

    private static void View(ContextContainer __1)
    {
        _eye = -1;
        if (!Active) return;
        var view = __1.Get<UniversalCameraData>();
        if (!view.xr.enabled || view.xr.singlePassEnabled || view.camera != APIBus.MainCamera ||
            view.cameraTargetDescriptor.width != 3036 || view.cameraTargetDescriptor.height != 3036) return;
        var matrix = view.GetViewMatrix();
        Vector3 position = matrix.inverse.GetColumn(3);
        matrix.m03 = matrix.m13 = matrix.m23 = 0;
        var vp = view.GetProjectionMatrix() * matrix;
        if (view.xr.multipassId == 0)
        {
            _leftFrame = -1;
            _left = vp;
            _position = position;
            _eye = 0;
        }
        else if (view.xr.multipassId == 1 && _leftFrame == Time.frameCount &&
                 _rightFrame != Time.frameCount && Vector3.Distance(position, _position) < .08f)
        {
            for (int i = 0; i < 16; i++)
                if (!(Mathf.Abs(_left[i] - vp[i]) <= 1e-5f)) return;
            _eye = 1;
        }
    }

    private static bool Depth(object __instance, RenderGraph __0, ref TextureHandle __1)
    {
        if (_eye < 0) return true;
        var desc = __0.GetTextureDesc(__1);
        if (desc.dimension != TextureDimension.Tex3D || !desc.enableRandomWrite) return true;
        if (_grid == null && _eye == 0)
            _grid = RTHandles.Alloc(desc.width, desc.height, slices: desc.slices, colorFormat: desc.colorFormat,
                dimension: desc.dimension, enableRandomWrite: true, filterMode: desc.filterMode,
                wrapMode: desc.wrapMode, name: "NOVR extinction grid");
        if (_grid == null || _grid.rt.width != desc.width || _grid.rt.height != desc.height ||
            _grid.rt.volumeDepth != desc.slices || _grid.rt.graphicsFormat != desc.colorFormat) return true;
        if (_eye == 0)
        {
            __1 = __0.ImportTexture(_grid);
            _leftFrame = Time.frameCount;
            _owner = __instance;
            return true;
        }
        if (_owner != __instance) return true;
        var shared = __0.ImportTexture(_grid);
        using var builder = __0.AddComputePass<BindData>("NOVR Shared Extinction", out _);
        builder.UseTexture(shared);
        builder.SetGlobalTextureAfterPass(shared, VolumeId);
        builder.AllowPassCulling(false);
        builder.SetRenderFunc(static (BindData _, ComputeGraphContext context) => { });
        _rightFrame = Time.frameCount;
        Pairs++;
        return false;
    }

    internal static bool Matches(bool active) => !Requested || (Active == active &&
        (_rightFrame == Time.frameCount) == active);

    internal static void Release()
    {
        Active = Requested = false;
        _owner = null;
        _grid?.Release();
        _grid = null;
    }
}
