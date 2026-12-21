using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using NOVR.VrCamera;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Full-resolution readbacks are deliberately excluded from delivery tests.
    private sealed class AmbientDepth : IDisposable
    {
        private readonly WorldPair _pair = new() { DepthSurvey = true };
        private readonly double[] _times = { 18.6,36.6,42.1,42.6,43.1,48.6,54.6 };
        private readonly string _path;
        private int _next;
        private CockpitCoveragePass.Coverage? _cover;
        private RendererListParams _parameters;
        private sealed class MaskDraw
        {
            internal Matrix4x4 View, Close, Projection;
            internal RendererListHandle List;
        }

        private void Track(RenderGraph graph, CockpitCoveragePass.Coverage cover, RendererListParams parameters)
        {
            if (_pair.Frame != Time.frameCount) return;
            _cover = cover;
            _parameters = parameters;
        }

        // Pixel-centre coverage only. The real cockpit uses MSAA.
        private TextureHandle Mask(RenderGraph graph, TextureHandle source, int eye)
        {
            if (_cover == null || _cover.Eye != eye) throw new InvalidOperationException("Missing coverage");
            var desc = graph.GetTextureDesc(source);
            if (desc.msaaSamples != MSAASamples.None) throw new InvalidOperationException("Expected sampled world depth");
            desc.name = "NOVR Survey Mask";
            desc.clearBuffer = true;
            var mask = graph.CreateTexture(desc);
            var list = graph.CreateRendererList(_parameters);
            using var builder = graph.AddRasterRenderPass<MaskDraw>("NOVR Survey Coverage",out var p);
            p.View = _cover.View;
            p.Close = _cover.Close;
            p.Projection = _cover.Projection;
            _cover = null;
            p.List = list;
            builder.UseRendererList(list);
            builder.SetRenderAttachmentDepth(mask,AccessFlags.Write);
            builder.AllowGlobalStateModification(true);
            builder.SetRenderFunc(static (MaskDraw draw,RasterGraphContext ctx) =>
            {
                ctx.cmd.SetViewProjectionMatrices(draw.View,draw.Close);
                ctx.cmd.DrawRendererList(draw.List);
                ctx.cmd.SetViewProjectionMatrices(draw.View,draw.Projection);
            });
            return mask;
        }

        internal AmbientDepth(string path, int width, int height)
        {
            _path = path;
            if (!SystemInfo.usesReversedZBuffer) throw new InvalidOperationException("Expected reversed Z");
            File.WriteAllText(Path.Combine(path,"ao-depth.csv"),"sample,frame,time,eye,a,b,skip,ambient\n");
            for (int i=0;i<2;i++)
            {
                _pair.Depth[i] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
                _pair.Color[i] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.R8,RenderTextureReadWrite.Linear);
                _pair.Mask[i] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
            }
            _pair.MaskPass = Mask;
            CockpitCoveragePass.Diagnostic = Track;
            RenderPipelineManager.beginCameraRendering += _pair.Enqueue;
        }

        internal void Arm(double elapsed)
        {
            if (_next >= _times.Length || elapsed < _times[_next]) return;
            _pair.Frame = Time.frameCount+1;
            _pair.Eyes = _pair.AmbientEyes = 0;
        }

        internal void Save(double elapsed)
        {
            if (_pair.Frame!=Time.frameCount) return;
            bool skip = ClearAirOcclusionPatch.SkippingThisFrame;
            if (_pair.Eyes!=3 || (!skip && _pair.AmbientEyes!=3))
                throw new InvalidOperationException($"Missing depth survey pair {_pair.Eyes}/{_pair.AmbientEyes}");
            for (int i=0;i<2;i++)
            {
                var projection = _pair.Projections[i];
                bool ambient = (_pair.AmbientEyes & (1<<i)) != 0;
                using var file = new BinaryWriter(File.Create(Path.Combine(_path,$"ao-depth-{_next}-{i}.bin")));
                file.Write(_pair.Depth[i].width);
                file.Write(_pair.Depth[i].height);
                void Copy(RenderTexture rt)
                {
                    var request = AsyncGPUReadback.Request(rt);
                    request.WaitForCompletion();
                    if (request.hasError) throw new InvalidOperationException("Failed to read world depth survey");
                    file.Write(request.GetData<byte>().ToArray());
                }
                Copy(_pair.Depth[i]);
                if (ambient) Copy(_pair.Color[i]);
                Copy(_pair.Mask[i]);
                File.AppendAllText(Path.Combine(_path,"ao-depth.csv"),FormattableString.Invariant(
                    $"{_next},{Time.frameCount},{elapsed:F5},{i},{projection.m22:R},{projection.m23:R},{skip},{ambient}\n"));
            }
            _next++;
        }

        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= _pair.Enqueue;
            CockpitCoveragePass.Diagnostic = null;
            foreach (var rt in _pair.Depth) RenderTexture.ReleaseTemporary(rt);
            foreach (var rt in _pair.Color) RenderTexture.ReleaseTemporary(rt);
            foreach (var rt in _pair.Mask) RenderTexture.ReleaseTemporary(rt);
        }
    }
}
