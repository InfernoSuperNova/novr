using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

// Record only a single untimed frame. This inspects recorded pass attachments,
// which can subsequently be merged or culled by the native pass compiler.
internal sealed class RenderGraphSurvey : IDisposable
{
    private readonly Harmony _patch = new("novr.diagnostics.graph");
    private static StreamWriter? _log;

    public RenderGraphSurvey(string path)
    {
        _patch.Patch(AccessTools.Method(typeof(RenderGraph), "EndRecordingAndExecute"),
            prefix: new HarmonyMethod(typeof(RenderGraphSurvey), nameof(Trace)));
        _log = File.CreateText(path);
        RenderPipelineManager.beginCameraRendering += CameraStart;
    }

    private static void CameraStart(ScriptableRenderContext context, Camera camera)
    {
        var data = camera.GetUniversalAdditionalCameraData();
        _log?.WriteLine($"Camera {camera.name} renderer={data.scriptableRenderer.GetHashCode()} clearDepth={data.clearDepth} " +
            $"mask={camera.cullingMask:X8} volumes={data.volumeLayerMask.value:X8} post={data.renderPostProcessing} " +
            $"aa={data.antialiasing} near={camera.nearClipPlane} far={camera.farClipPlane}");
    }

    private static void Trace(RenderGraph __instance)
    {
        if (_log == null) return;
        try
        {
            _log.WriteLine($"Native passes={__instance.nativeRenderPassesEnabled}");
            var passes = (IEnumerable)AccessTools.Field(typeof(RenderGraph), "m_RenderPasses").GetValue(__instance);
            foreach (var pass in passes)
            {
                object Read(string key) => AccessTools.Property(pass.GetType(), key).GetValue(pass);
                _log.Write(Read("name"));
                var colors = (Array)Read("colorBufferAccess");
                for (int i = 0; i <= (int)Read("colorBufferMaxIndex"); i++)
                    Attachment(__instance, colors.GetValue(i), "color");
                Attachment(__instance, Read("depthAccess"), "depth");
                _log.WriteLine();
            }
        }
        catch (Exception ex) { _log.WriteLine(ex); }
    }

    private static void Attachment(RenderGraph graph, object access, string label)
    {
        var texture = (TextureHandle)AccessTools.Field(access.GetType(), "textureHandle").GetValue(access);
        if (!texture.IsValid()) return;
        TextureDesc desc;
        try { desc = graph.GetTextureDesc(texture); }
        catch (ArgumentException)
        {
            // Built-in backbuffers expose target info but have no TextureDesc.
            var target = graph.GetRenderTargetInfo(texture);
            _log?.Write($" | {label}=external {target.width}x{target.height} {target.format} samples={target.msaaSamples} bindMS={target.bindMS}");
            return;
        }
        _log?.Write($" | {label}={desc.name} {desc.width}x{desc.height} {desc.format} {desc.msaaSamples} bindMS={desc.bindTextureMS}");
    }

    public void Dispose()
    {
        RenderPipelineManager.beginCameraRendering -= CameraStart;
        _patch.UnpatchSelf();
        _log?.Dispose();
        _log = null;
    }
}
