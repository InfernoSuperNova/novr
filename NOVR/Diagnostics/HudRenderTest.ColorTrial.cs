using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Mark only the opaque copy, never the camera color attachment.
    private sealed class CockpitColorProbe : ScriptableRenderPass
    {
        internal int Eyes;
        private sealed class Payload { internal int Eye; }

        internal CockpitColorProbe() => renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
        {
            var camera = frameData.Get<UniversalCameraData>();
            var resources = frameData.Get<UniversalResourceData>();
            var copy = resources.cameraOpaqueTexture;
            if (!camera.xr.enabled || camera.xr.singlePassEnabled || !copy.IsValid() ||
                copy.Equals(resources.activeColorTexture)) return;
            using var builder = graph.AddRasterRenderPass<Payload>("NOVR Mark Cockpit Copy", out var data);
            data.Eye = camera.xr.multipassId;
            builder.SetRenderAttachment(copy, 0, AccessFlags.Write);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc((Payload pass, RasterGraphContext context) =>
            {
                context.cmd.ClearRenderTarget(RTClearFlags.Color, Color.magenta, 1, 0);
                Eyes |= 1 << pass.Eye;
            });
        }
    }

    private IEnumerator CockpitColorTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var cockpit = main.GetUniversalAdditionalCameraData().cameraStack.Find(c => c != null && c.name == "cockpitRenderer");
        var displays = new List<XRDisplaySubsystem>();
        SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        if (cockpit == null || display == null) { _surveyFailure = "Missing cockpit or display"; yield break; }
        var pass = new CockpitColorProbe();
        var scale = Time.timeScale;
        var end = new WaitForEndOfFrame();
        bool mark = false;
        void Enqueue(ScriptableRenderContext context, Camera camera)
        {
            if (mark && camera == cockpit) camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(pass);
        }
        Time.timeScale = 0;
        RenderPipelineManager.beginCameraRendering += Enqueue;
        try
        {
            foreach (var mode in new[] { "reference", "marked", "reference2" })
            {
                mark = mode == "marked";
                yield return new WaitForSecondsRealtime(.5f);
                pass.Eyes = 0;
                using (new RenderGraphSurvey(Path.Combine(_output, $"{mode}-graph.txt"))) yield return end;
                if (pass.Eyes != (mark ? 3 : 0) || !probe.Matches(width, height, true, false))
                { _surveyFailure = $"Invalid cockpit color probe during {mode}, eyes={pass.Eyes}"; yield break; }
                for (int eye = 0; eye < 2; eye++) SaveEye(display, eye, mode);
            }
        }
        finally
        {
            RenderPipelineManager.beginCameraRendering -= Enqueue;
            Time.timeScale = scale;
        }
    }

    private IEnumerator ColorTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var data = main.GetUniversalAdditionalCameraData();
        var original = data.requiresColorOption;
        var copySetting = ModConfiguration.Instance.SkipWorldColorCopy;
        var initialSetting = copySetting.Value;
        var end = new WaitForEndOfFrame();
        try
        {
            var materials = new List<Material>();
            using (var log = File.CreateText(Path.Combine(_output, "opaque-consumers.txt")))
            {
                log.WriteLine($"world color option={original}");
                foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                {
                    if (r == null || !r.gameObject.scene.IsValid()) continue;
                    r.GetSharedMaterials(materials);
                    foreach (var material in materials)
                        if (material != null && material.shader != null && material.shader.name == "Shader Graphs/canopy_int")
                            log.WriteLine($"{r.name} layer={r.gameObject.layer} active={r.enabled && r.gameObject.activeInHierarchy} visible={r.isVisible}");
                }
            }
            yield return CompareViews(probe, width, height, "color", skip => copySetting.Value = skip,
                skip => probe.OpaqueRequests == (skip ? 0 : 2));
            copySetting.Value = true;
            data.requiresColorOption = CameraOverrideOption.On;
            yield return end;
            if (probe.OpaqueRequests != 2) _surveyFailure = "Explicit world color request lost.";
        }
        finally
        {
            data.requiresColorOption = original;
            copySetting.Value = initialSetting;
        }
    }

    private IEnumerator DecalTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var renderer = main.GetUniversalAdditionalCameraData().scriptableRenderer;
        var features = (List<ScriptableRendererFeature>)AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures").GetValue(renderer);
        var feature = features.Find(f => f is DecalRendererFeature && f.isActive);
        if (feature == null) { _surveyFailure = "No active decal renderer"; yield break; }
        using (var log = File.CreateText(Path.Combine(_output, "decals.txt")))
        {
            int total = 0, active = 0;
            foreach (var projector in Resources.FindObjectsOfTypeAll<DecalProjector>())
            {
                if (!projector.gameObject.scene.IsValid()) continue;
                total++;
                if (projector.isActiveAndEnabled) active++;
            }
            log.WriteLine($"Projectors total={total} active={active}");
            var materials = new List<Material>();
            foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (r == null || !r.gameObject.scene.IsValid()) continue;
                r.GetSharedMaterials(materials);
                foreach (var m in materials)
                    if (m != null && m.FindPass("DBufferMesh") >= 0)
                        log.WriteLine($"Mesh {m.shader.name} active={r.enabled && r.gameObject.activeInHierarchy} visible={r.isVisible}");
            }
        }
        var setting = ModConfiguration.Instance.SkipEmptyDecals;
        var initial = setting.Value;
        var path = Path.Combine(_output, "decals.txt");
        try
        {
            EmptyDecalPatch.Empty = EmptyDecalPatch.MeshOrPending = EmptyDecalPatch.Projectors = 0;
            yield return CompareViews(probe, width, height, "decal", skip => setting.Value = skip, _ => feature.isActive);
            File.AppendAllText(path, $"Empty={EmptyDecalPatch.Empty} mesh or pending={EmptyDecalPatch.MeshOrPending} projectors={EmptyDecalPatch.Projectors}\n");
            setting.Value = true;
            yield return CheckDecalFallback(main, path);
        }
        finally { setting.Value = initial; }
    }

    private IEnumerator CheckDecalFallback(Camera main, string path)
    {
        var shader = Shader.Find("Shader Graphs/scorchMark");
        if (shader == null) { _surveyFailure = "Missing decal shader"; yield break; }
        var material = new Material(shader);
        var obj = GameObject.CreatePrimitive(PrimitiveType.Quad);
        var end = new WaitForEndOfFrame();
        try
        {
            obj.GetComponent<Collider>().enabled = false;
            obj.transform.SetParent(main.transform, false);
            obj.transform.localPosition = Vector3.forward * 3;
            obj.GetComponent<Renderer>().sharedMaterial = material;
            var meshes = EmptyDecalPatch.MeshOrPending;
            yield return end;
            yield return end;
            var hits = EmptyDecalPatch.MeshOrPending - meshes;
            File.AppendAllText(path, $"Mesh fallback views={hits} visible={obj.GetComponent<Renderer>().isVisible}\n");
            if (hits < 2) _surveyFailure = "Mesh decal missing from cull";
            obj.GetComponent<Renderer>().enabled = false;
            var projector = obj.AddComponent<DecalProjector>();
            projector.material = material;
            var groups = EmptyDecalPatch.Projectors;
            yield return end;
            yield return end;
            hits = EmptyDecalPatch.Projectors - groups;
            File.AppendAllText(path, $"Projector fallback views={hits}\n");
            if (hits < 2) _surveyFailure = "Projector fallback missing";
        }
        finally
        {
            Destroy(obj);
            Destroy(material);
        }
    }

    private IEnumerator PostTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var stack = main.GetUniversalAdditionalCameraData().cameraStack;
        var cockpit = stack.Find(c => c != null && c.name == "cockpitRenderer");
        var post = stack.Find(c => c != null && c.name == "postProcessingRenderer");
        if (post == null || cockpit == null || !post.isActiveAndEnabled || !cockpit.isActiveAndEnabled ||
            !VrUi.HudLayerRendering.Active)
        {
            _surveyFailure = "Missing cockpit, post camera or HUD renderer";
            yield break;
        }
        var dest = cockpit.GetUniversalAdditionalCameraData();
        var source = post.GetUniversalAdditionalCameraData();
        if (dest.renderPostProcessing || !source.renderPostProcessing)
        {
            _surveyFailure = "Unexpected post-processing configuration";
            yield break;
        }
        var mask = dest.volumeLayerMask;
        var trigger = dest.volumeTrigger;
        using (var log = File.CreateText(Path.Combine(_output, "post-layer.txt")))
        {
            foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                if (r != null && r.gameObject.scene.IsValid() && (post.cullingMask & (1 << r.gameObject.layer)) != 0)
                    log.WriteLine($"{r.name} active={r.enabled && r.gameObject.activeInHierarchy} visible={r.isVisible}");
        }
        var setting = ModConfiguration.Instance.MergeCockpitPostProcessing;
        var initial = setting.Value;
        var previous = 0;
        void Apply(bool trial)
        {
            setting.Value = trial;
            previous = CockpitPostProcessingPatch.MergedStacks;
        }
        bool Valid(bool trial)
        {
            var merged = CockpitPostProcessingPatch.MergedStacks != previous;
            previous = CockpitPostProcessingPatch.MergedStacks;
            return merged == trial && !dest.renderPostProcessing && post.enabled && stack.Contains(post) &&
                dest.volumeLayerMask.value == mask.value && dest.volumeTrigger == trigger;
        }
        try { yield return CompareViews(probe, width, height, "post", Apply, Valid); }
        finally { setting.Value = initial; }
    }

    private IEnumerator StackTrial(BenchmarkTargetProbe probe, int width, int height)
    {
        var settings = ModConfiguration.Instance;
        var color = settings.SkipWorldColorCopy.Value;
        var decals = settings.SkipEmptyDecals.Value;
        var post = settings.MergeCockpitPostProcessing.Value;
        var stacks = 0;
        var views = 0;
        void Apply(bool trial)
        {
            settings.SkipWorldColorCopy.Value = trial;
            settings.SkipEmptyDecals.Value = trial;
            settings.MergeCockpitPostProcessing.Value = trial;
            stacks = CockpitPostProcessingPatch.MergedStacks;
            views = EmptyDecalPatch.Empty;
        }
        bool Valid(bool trial)
        {
            var merged = CockpitPostProcessingPatch.MergedStacks != stacks;
            var empty = EmptyDecalPatch.Empty != views;
            stacks = CockpitPostProcessingPatch.MergedStacks;
            views = EmptyDecalPatch.Empty;
            return trial == merged && trial == empty && probe.OpaqueRequests == (trial ? 0 : 2);
        }
        try { yield return CompareViews(probe, width, height, "stack", Apply, Valid); }
        finally
        {
            settings.SkipWorldColorCopy.Value = color;
            settings.SkipEmptyDecals.Value = decals;
            settings.MergeCockpitPostProcessing.Value = post;
        }
    }

    private IEnumerator CompareViews(BenchmarkTargetProbe probe, int width, int height, string label,
        Action<bool> apply, Func<bool, bool> valid, CockpitAlphaTrial? alpha = null)
    {
        var samples = probe.Descriptor.msaaSamples;
        var scale = Time.timeScale;
        var path = Path.Combine(_output, label + "-costs.txt");
        var end = new WaitForEndOfFrame();
        var displays = new List<XRDisplaySubsystem>();
        SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        Time.timeScale = 0;
        try
        {
            bool direct = label == "cloudmask" && CloudMaskTrial.CompareDirect;
            bool SetMode(string mode)
            {
                if (direct) CloudMaskTrial.Direct = mode.StartsWith("direct", StringComparison.Ordinal);
                bool enabled = !mode.StartsWith("reference", StringComparison.Ordinal);
                apply(enabled);
                return enabled;
            }
            var windows = direct
                ? new[] { "reference", "skip", "direct", "skip2", "direct2", "reference2", "direct3", "reference3", "skip3" }
                : new[] { "reference", "skip", "skip2", "reference2", "skip3", "reference3" };
            foreach (var mode in windows)
            {
                var skip = SetMode(mode);
                yield return new WaitForSecondsRealtime(1.5f);
                yield return end;
                var profile = new FrameProfile();
                var start = Time.realtimeSinceStartupAsDouble;
                var previous = start;
                while (previous - start < 4)
                {
                    yield return end;
                    var now = Time.realtimeSinceStartupAsDouble;
                    if (!probe.Matches(width, height, true, false) || probe.Descriptor.msaaSamples != samples ||
                        !valid(skip))
                    {
                        _surveyFailure = $"Lost stereo, trial setting or MSAA during {mode}";
                        File.AppendAllText(path, _surveyFailure);
                        yield break;
                    }
                    profile.Record((now - previous) * 1000);
                    previous = now;
                }
                File.AppendAllText(path, $"{mode} samples={samples} {profile.Report()}\n");
            }
            // Defer GPU readback and PNG allocations until all measurements finish.
            if (display == null) { _surveyFailure = "No active display for color trial."; yield break; }
            // Force a distinctive value into unwritten texels after the timing
            // windows. A final positive control must visibly affect both eyes.
            _paintCloudMargins = false;
            var captures = direct ? new[] { "reference", "skip", "direct", "direct2", "skip2", "reference2" }
                : new[] { "reference", "skip", "skip2", "reference2" };
            foreach (var mode in captures)
            {
                var skip = SetMode(mode);
                if (label == "cloudquality") for (int warm=0; warm<12; warm++) yield return end;
                if (label == "clearair") yield return new WaitForSecondsRealtime(.65f);
                yield return end;
                if (mode is "reference" or "skip" or "direct")
                    using (new RenderGraphSurvey(Path.Combine(_output, $"{mode}-graph.txt")))
                        yield return end;
                yield return end;
                if (CloudReconstruction.CompareSharing)
                {
                    // Compare equal phases after at least two complete history cycles.
                    for (int i=0; i<8; i++) yield return end;
                    while (CloudReconstruction.PhaseIndex != 0) yield return end;
                }
                if ((label is "aoblur" or "terrainpack" or "terraindepth" or "solartiles" or "cloudquality" or "terraincache" or "terrainfar" or "terrainfilter" or "terrainorder" or "cloudmask" or "cockpitalpha" or "cloudrebuild" or "occluders" or "cockpitdepth" or "clearair" or "cloudscale" or "cloudsteps" or "cloudspacing" or "cloudstride") && !valid(skip))
                {
                    _surveyFailure = $"Unexpected {label} state during {mode}";
                    yield break;
                }
                for (var eye = 0; eye < 2; eye++) SaveEye(display, eye, mode);
            }
            if (label == "cloudmask" || (label == "cloudrebuild" && CloudReconstruction.Interleaved)) yield return CaptureMaskedClouds(probe, width, height, apply, valid);
            if (alpha != null) yield return alpha.Capture(_output, width, height);
            if (label == "occluders")
            {
                CockpitOcclusionTrial.Control = true;
                foreach (var mode in new[] { "exposed", "masked" })
                {
                    bool mask = mode == "masked";
                    apply(mask);
                    yield return end;
                    yield return end;
                    if (!valid(mask)) { _surveyFailure = "Occlusion control inactive"; yield break; }
                    for (var eye = 0; eye < 2; eye++) SaveEye(display, eye, mode);
                }
                CockpitOcclusionTrial.Control = false;
                if (ModConfiguration.Instance.CockpitCoverage.Value)
                {
                    // A separate post camera means this stack has no verified
                    // cockpit depth clear. The early draw must stay out.
                    var merge = ModConfiguration.Instance.MergeCockpitPostProcessing;
                    var original = merge.Value;
                    var pass = CockpitCoveragePass.Instance;
                    int startViews = pass.Views;
                    try
                    {
                        merge.Value = false;
                        yield return end;
                        yield return end;
                        if (pass.Views != startViews || !probe.Matches(width, height, true, false))
                        {
                            _surveyFailure = "Unexpected coverage or lost stereo in the unmerged camera stack";
                            yield break;
                        }
                    }
                    finally { merge.Value = original; }
                    yield return end;
                    yield return end;
                    if (!valid(true)) { _surveyFailure = "Coverage did not resume"; yield break; }
                    File.WriteAllText(Path.Combine(_output, "coverage-fallback.txt"), "Unmerged skipped, stereo resumed.");
                }
                apply(false);
                using var coverage = new CockpitAlphaTrial();
                yield return coverage.Capture(_output, width, height);
            }
            if (label == "ambient")
                yield return AmbientControls(probe, display, apply);
            if (label == "allocation")
            {
                // Distinguish the gameplay crop from the poison clear and
                // independent reference drift without altering the threshold.
                foreach (var mode in new[] { "placebo", "margin", "margin2", "placebo2" })
                {
                    _paintCloudMargins = mode.StartsWith("margin", StringComparison.Ordinal);
                    apply(_paintCloudMargins);
                    yield return end;
                    yield return end;
                    for (var eye = 0; eye < 2; eye++) SaveEye(display, eye, mode);
                }
                _paintCloudMargins = true;
                _paintControl = true;
                apply(true);
                yield return end;
                yield return end;
                for (var eye = 0; eye < 2; eye++) SaveEye(display, eye, "painted");
            }
        }
        finally
        {
            Time.timeScale = scale;
            apply(false);
        }
    }
}
