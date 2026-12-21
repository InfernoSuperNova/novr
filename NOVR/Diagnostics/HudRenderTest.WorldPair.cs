using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Capture linear opaque colour before clouds, sky, overlay and post.
    // The sampled prepass depth is independent of the MSAA colour resolve.
    private sealed class WorldPair : ScriptableRenderPass
    {
        internal readonly RenderTexture[] Color = new RenderTexture[2], Depth = new RenderTexture[2];
        internal readonly RenderTexture[] Normal = new RenderTexture[2];
        internal bool DepthSurvey;
        internal readonly RenderTexture[] Mask = new RenderTexture[2];
        internal Func<RenderGraph,TextureHandle,int,TextureHandle>? MaskPass;
        internal int AmbientEyes;
        internal readonly Matrix4x4[] Projections = new Matrix4x4[2];
        internal int Frame, Eyes;
        internal WorldPair() => renderPassEvent = RenderPassEvent.AfterRenderingOpaques;

        private sealed class PairData
        {
            internal TextureHandle Color, Depth, Normal, Ambient, Mask;
            internal int Eye;
        }

        internal void Enqueue(ScriptableRenderContext context, Camera camera)
        {
            if (camera == APIBus.MainCamera && Frame == Time.frameCount)
                camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(this);
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer context)
        {
            var camera = context.Get<UniversalCameraData>();
            if (camera.camera != APIBus.MainCamera || !camera.xr.enabled || camera.xr.singlePassEnabled) return;
            var resources = context.Get<UniversalResourceData>();
            var mask = MaskPass?.Invoke(graph,resources.cameraDepthTexture,camera.xr.multipassId) ?? default;
            using var builder = graph.AddUnsafePass<PairData>("Capture opaque world", out var data);
            data.Eye = camera.xr.multipassId;
            data.Depth = resources.cameraDepthTexture;
            if (DepthSurvey)
            {
                data.Mask = mask;
                builder.UseTexture(mask);
                Projections[data.Eye] = GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(), true);
                data.Ambient = resources.ssaoTexture;
                if (data.Ambient.IsValid()) builder.UseTexture(data.Ambient);
            }
            else
            {
                data.Color = resources.activeColorTexture;
                builder.UseTexture(data.Color);
            }
            builder.UseTexture(data.Depth);
            if (Normal[data.Eye] != null)
            {
                data.Normal = resources.cameraNormalsTexture;
                builder.UseTexture(data.Normal);
            }
            builder.AllowPassCulling(false);
            builder.SetRenderFunc((PairData p, UnsafeGraphContext c) =>
            {
                RTHandle depth = p.Depth;
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(c.cmd);
                if (!DepthSurvey)
                {
                    RTHandle color = p.Color;
                    cmd.Blit(color.rt,Color[p.Eye]);
                }
                else if (p.Ambient.IsValid())
                {
                    RTHandle ambient = p.Ambient;
                    cmd.Blit(ambient.rt,Color[p.Eye]);
                    AmbientEyes |= 1 << p.Eye;
                }
                cmd.Blit(depth.rt,Depth[p.Eye]);
                if (DepthSurvey)
                {
                    RTHandle coverage = p.Mask;
                    cmd.Blit(coverage.rt,Mask[p.Eye]);
                }
                if (Normal[p.Eye] != null)
                {
                    RTHandle normal = p.Normal;
                    cmd.Blit(normal.rt,Normal[p.Eye]);
                }
                Eyes |= 1 << p.Eye;
            });
        }
    }

    private IEnumerator CaptureWorldPair(BenchmarkTargetProbe probe, int width, int height)
    {
        bool trees = Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "treepair";
        var patch = new Harmony("novr.diagnostics.world-trees");
        var scale = Time.timeScale;
        var pair = new WorldPair();
        var end = new WaitForEndOfFrame();
        try
        {
            if (trees)
            {
                Time.timeScale = 0;
                patch.Patch(AccessTools.Method(typeof(TreeRenderer),"Render"),
                    prefix: new HarmonyMethod(typeof(HudRenderTest),nameof(TreeDrawProbe)));
            }
            for (int eye=0; eye<2; eye++)
            {
                pair.Color[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
                pair.Depth[eye] = RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear);
            }
            RenderPipelineManager.beginCameraRendering += pair.Enqueue;
            for (int sample=0; sample<3; sample++)
            {
                _omitTreeDraw = trees && sample == 1;
                _treeDrawCalls = 0;
                if (trees || sample > 0) yield return new WaitForSecondsRealtime(.85f);
                yield return end;
                pair.Frame = Time.frameCount+1;
                pair.Eyes = 0;
                yield return end;
                if (pair.Frame != probe.Frame || pair.Eyes != 3 || !probe.Matches(width,height,true,false))
                    throw new InvalidOperationException("Incomplete world capture");
                if (trees && _treeDrawCalls == 0) throw new InvalidOperationException("No tree draw calls");
                using var file = new BinaryWriter(File.Create(Path.Combine(_output,$"world-{sample}.bin")));
                file.Write(width);
                file.Write(height);
                void Save(RenderTexture rt)
                {
                    var req = AsyncGPUReadback.Request(rt);
                    req.WaitForCompletion();
                    if (req.hasError) throw new InvalidOperationException("World readback failed");
                    file.Write(req.GetData<byte>().ToArray());
                }
                for (int eye=0; eye<2; eye++)
                {
                    var m = eye == 0 ? probe.LeftVP : probe.RightVP;
                    for (int i=0;i<4;i++)
                    for (int j=0;j<4;j++) file.Write(m[i,j]);
                    Save(pair.Color[eye]);
                    Save(pair.Depth[eye]);
                }
            }
        }
        finally
        {
            if (trees)
            {
                _omitTreeDraw = false;
                Time.timeScale = scale;
                patch.UnpatchSelf();
            }
            RenderPipelineManager.beginCameraRendering -= pair.Enqueue;
            foreach (var rt in pair.Color) if (rt != null) RenderTexture.ReleaseTemporary(rt);
            foreach (var rt in pair.Depth) if (rt != null) RenderTexture.ReleaseTemporary(rt);
        }
    }
}
