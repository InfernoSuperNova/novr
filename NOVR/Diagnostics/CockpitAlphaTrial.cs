using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

// Format-only timing, followed by an untimed clear to isolate cockpit coverage.
internal sealed class CockpitAlphaTrial : IDisposable
{
    private const GraphicsFormat Format = GraphicsFormat.R16G16B16A16_SFloat;
    private readonly Harmony _patch = new("novr.diagnostics.cockpit-alpha");
    private static bool _active;
    private readonly RenderTexture[] _copies = new RenderTexture[4];
    private int _cleared, _written;

    internal CockpitAlphaTrial()
    {
        _patch.Patch(AccessTools.Method(typeof(UniversalRenderPipeline), "RenderSingleCamera",
            new[] { typeof(ScriptableRenderContext), typeof(UniversalCameraData) }),
            prefix: new HarmonyMethod(typeof(CockpitAlphaTrial), nameof(SetFormat)));
    }

    private static void SetFormat(UniversalCameraData __1)
    {
        if (_active && __1.xr.enabled && !__1.xr.singlePassEnabled &&
            (__1.camera == APIBus.MainCamera || __1.camera == CockpitPostProcessingPatch.MergedCockpit))
            __1.cameraTargetDescriptor.graphicsFormat = Format;
    }

    internal void Apply(bool active) => _active = active;

    private sealed class CopyPass : ScriptableRenderPass
    {
        private readonly CockpitAlphaTrial _trial;
        private readonly int _offset;

        internal CopyPass(CockpitAlphaTrial trial, int offset)
        {
            _trial = trial;
            _offset = offset;
            renderPassEvent = offset == 0 ? RenderPassEvent.AfterRenderingOpaques : RenderPassEvent.AfterRenderingTransparents;
        }

        private sealed class CopyData
        {
            internal TextureHandle Color;
            internal int Index;
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
        {
            var camera = frameData.Get<UniversalCameraData>();
            if (!camera.xr.enabled || camera.xr.singlePassEnabled || camera.camera != CockpitPostProcessingPatch.MergedCockpit) return;
            using var builder = graph.AddUnsafePass<CopyData>("Read cockpit coverage", out var data);
            data.Index = _offset + camera.xr.multipassId;
            data.Color = frameData.Get<UniversalResourceData>().activeColorTexture;
            builder.UseTexture(data.Color);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc((CopyData pass, UnsafeGraphContext context) =>
            {
                RTHandle src = pass.Color;
                var dst = _trial._copies[pass.Index];
                if (src.rt.graphicsFormat != Format || src.rt.width != dst.width || src.rt.height != dst.height) return;
                CommandBufferHelpers.GetNativeCommandBuffer(context.cmd).Blit(src.rt, dst);
                _trial._written |= 1 << pass.Index;
            });
        }
    }

    private void Enqueue(ScriptableRenderContext context, Camera camera)
    {
        if (camera != CockpitPostProcessingPatch.MergedCockpit) return;
        var renderer = camera.GetUniversalAdditionalCameraData().scriptableRenderer;
        renderer.EnqueuePass(new CopyPass(this, 0));
        renderer.EnqueuePass(new CopyPass(this, 2));
    }

    private bool Isolate(RasterCommandBuffer cmd, UniversalCameraData data)
    {
        if (data.xr.enabled && data.camera == CockpitPostProcessingPatch.MergedCockpit)
        {
            cmd.ClearRenderTarget(RTClearFlags.Color, Color.clear, 1, 0);
            _cleared |= 1 << data.xr.multipassId;
        }
        return true;
    }

    internal IEnumerator Capture(string output, int width, int height)
    {
        Apply(true);
        try
        {
            for (int i = 0; i < 4; ++i)
                _copies[i] = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            CockpitOcclusionPatch.Diagnostic = Isolate;
            RenderPipelineManager.beginCameraRendering += Enqueue;
            yield return new WaitForEndOfFrame();
            if (_written != 15 || _cleared != 3)
                throw new InvalidOperationException($"Incomplete cockpit coverage: cleared={_cleared} written={_written}");
            for (int i = 0; i < 4; ++i)
            {
                var request = AsyncGPUReadback.Request(_copies[i], 0);
                request.WaitForCompletion();
                if (request.hasError) throw new InvalidOperationException("Cockpit readback failed");
                var rgba = request.GetData<ushort>();
                var alpha = new ushort[width * height];
                for (int j = 0; j < alpha.Length; ++j) alpha[j] = rgba[j*4+3];
                var bytes = new byte[alpha.Length * 2];
                Buffer.BlockCopy(alpha, 0, bytes, 0, bytes.Length);
                string stage = i < 2 ? "opaque" : "transparent";
                File.WriteAllBytes(Path.Combine(output, $"{stage}-eye{i%2}.f16"), bytes);
            }
        }
        finally
        {
            RenderPipelineManager.beginCameraRendering -= Enqueue;
            CockpitOcclusionPatch.Diagnostic = null;
            foreach (var rt in _copies) if (rt != null) RenderTexture.ReleaseTemporary(rt);
            Apply(false);
        }
    }

    public void Dispose()
    {
        Apply(false);
        _patch.UnpatchSelf();
    }
}
