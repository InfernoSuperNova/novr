using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NOVR.VrCamera;
using NuclearOption.Effects.VolumetricClouds;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Compare the private copy with a late write to sampled scene depth.
    // All arms keep the same MSAA cockpit coverage before world opaques.
    private sealed class CloudMaskTrial : IDisposable
    {
        private readonly Harmony _patch = new("novr.diagnostics.cloud-mask");
        private readonly bool _original = ModConfiguration.Instance.CockpitCoverage.Value;
        private static bool _enabled;
        internal static bool Direct;
        internal static bool CompareDirect => Environment.GetEnvironmentVariable("NOVR_CLOUD_MASK_DIRECT") == "1";
        private static RenderGraph? _graph;
        private static CockpitCoveragePass.Coverage? _pending;
        private static RendererListParams _parameters;
        private static TextureHandle _source, _masked;
        private static int _frame, _draws, _consumers;

        private sealed class CopyDepth
        {
            internal TextureHandle Source, Destination;
        }

        private sealed class DrawDepth
        {
            internal RendererListHandle Opaque;
            internal CockpitCoveragePass.Coverage Cover = null!;
        }

        internal CloudMaskTrial()
        {
            Direct = CompareDirect;
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
            _patch.Patch(AccessTools.Method(pass, "RecordRaymarchPass"),
                prefix: new HarmonyMethod(typeof(CloudMaskTrial), nameof(Raymarch)));
            _patch.Patch(AccessTools.Method(pass, "RecordCompositePass"),
                prefix: new HarmonyMethod(typeof(CloudMaskTrial), nameof(Composite)),
                postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(RecordCloudCapture)));
            CockpitCoveragePass.Diagnostic = Track;
            ModConfiguration.Instance.CockpitCoverage.Value = true;
        }

        private static void Track(RenderGraph graph, CockpitCoveragePass.Coverage cover, RendererListParams parameters)
        {
            _parameters = parameters;
            if (_frame != Time.frameCount)
            {
                _frame = Time.frameCount;
                _draws = _consumers = 0;
            }
            _graph = graph;
            _pending = cover;
            _masked = default;
        }

        private static void Raymarch(RenderGraph __0, ref TextureHandle depthTexture)
        {
            if (!_enabled || _pending == null || _graph != __0 || _frame != Time.frameCount) return;
            var desc = __0.GetTextureDesc(depthTexture);
            if (desc.msaaSamples != MSAASamples.None || desc.width != 3036 || desc.height != 3036) return;
            desc.name = "NOVR Cloud Depth";
            desc.clearBuffer = false;
            _source = depthTexture;
            if (Direct) _masked = _source;
            else
            {
                _masked = __0.CreateTexture(desc);
                using (var builder = __0.AddUnsafePass<CopyDepth>("NOVR Copy Cloud Depth", out var copy))
                {
                    copy.Source = _source;
                    copy.Destination = _masked;
                    builder.UseTexture(_source);
                    builder.UseTexture(_masked, AccessFlags.WriteAll);
                    builder.SetRenderFunc(static (CopyDepth p, UnsafeGraphContext context) =>
                    {
                        RTHandle src = p.Source, dst = p.Destination;
                        CommandBufferHelpers.GetNativeCommandBuffer(context.cmd).CopyTexture(src.rt, dst.rt);
                    });
                }
            }
            // A renderer list is single-use. Reuse the culling results only.
            var list = __0.CreateRendererList(_parameters);
            using (var builder = __0.AddRasterRenderPass<DrawDepth>("NOVR Mask Cloud Depth", out var draw))
            {
                draw.Cover = _pending;
                draw.Opaque = list;
                builder.UseRendererList(list);
                builder.SetRenderAttachmentDepth(_masked, AccessFlags.ReadWrite);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (DrawDepth p, RasterGraphContext ctx) =>
                {
                    var c = p.Cover;
                    ctx.cmd.SetViewProjectionMatrices(c.View, c.Close);
                    ctx.cmd.DrawRendererList(p.Opaque);
                    ctx.cmd.SetViewProjectionMatrices(c.View, c.Projection);
                    _draws |= 1 << c.Eye;
                });
            }
            depthTexture = _masked;
        }

        private static void Composite(RenderGraph __0, ref TextureHandle depthTexture)
        {
            if (_pending == null || _graph != __0 || _frame != Time.frameCount) return;
            if (_enabled && _masked.IsValid() && depthTexture.Equals(_source))
            {
                depthTexture = _masked;
                _consumers |= 1 << _pending.Eye;
            }
            _pending = null;
            _graph = null;
        }

        internal void Apply(bool enabled) => _enabled = enabled;
        internal bool Valid(bool enabled) => _enabled == enabled && _frame == Time.frameCount &&
            CockpitCoveragePass.Instance.Valid && _draws == (enabled ? 3 : 0) && _consumers == _draws;

        public void Dispose()
        {
            CockpitCoveragePass.Diagnostic = null;
            _pending = null;
            _graph = null;
            _enabled = Direct = false;
            _patch.UnpatchSelf();
            ModConfiguration.Instance.CockpitCoverage.Value = _original;
        }
    }

    private IEnumerator CaptureMaskedClouds(BenchmarkTargetProbe probe, int width, int height,
        Action<bool> apply, Func<bool,bool> valid)
    {
        var end = new WaitForEndOfFrame();
        try
        {
            for (int eye = 0; eye < 2; eye++)
            {
                DepthCopies[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
                CloudCopies[eye] = RenderTexture.GetTemporary(width/4,height/4,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            }
            bool phases = CloudReconstruction.Interleaved && !CloudReconstruction.FixedSamples && !CloudReconstruction.CompareSharing;
            foreach (var mode in phases ? new[] { "reference","a","b","c","d" } : CloudMaskTrial.CompareDirect ? new[] { "reference", "skip", "direct" } : new[] { "reference", "skip" })
            {
                bool enabled = mode != "reference";
                CloudMaskTrial.Direct = mode == "direct";
                apply(enabled);
                if (CloudReconstruction.CompareSharing)
                {
                    for (int i=0; i<8; i++) yield return end;
                    while (!CloudReconstruction.FixedSamples && CloudReconstruction.PhaseIndex != 2) yield return end;
                }
                _copyEyes = 0;
                _copyFrame = Time.frameCount + 1;
                yield return end;
                if (_copyEyes != 2 || !probe.LeftFirst || probe.Frame != _copyFrame || !valid(enabled))
                    throw new InvalidOperationException("Cloud coverage readback lost stereo");
                var folder = enabled && phases ? $"phase{CloudReconstruction.PhaseIndex}" : mode;
                var dir = Directory.CreateDirectory(Path.Combine(_output, folder)).FullName;
                for (int eye = 0; eye < 2; eye++) SaveClip(dir, eye, APIBus.MainCamera!);
            }
        }
        finally
        {
            _copyFrame = -1;
            foreach (var rt in DepthCopies) if (rt != null) RenderTexture.ReleaseTemporary(rt);
            foreach (var rt in CloudCopies) if (rt != null) RenderTexture.ReleaseTemporary(rt);
            Array.Clear(DepthCopies, 0, 2);
            Array.Clear(CloudCopies, 0, 2);
        }
    }
}
