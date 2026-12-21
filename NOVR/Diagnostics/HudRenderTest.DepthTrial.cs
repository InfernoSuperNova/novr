using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CockpitDepthTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var cockpit = main.GetUniversalAdditionalCameraData().cameraStack.Find(c => c != null && c.name == "cockpitRenderer");
        if (cockpit == null) { _surveyFailure = "Missing cockpit overlay"; yield break; }
        var data = cockpit.GetUniversalAdditionalCameraData();
        var original = data.requiresDepthOption;
        var option = ModConfiguration.Instance.SkipCockpitDepthCopy;
        var previous = option.Value;
        var shaders = new SortedSet<string>();
        var materials = new List<Material>();
        foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
        {
            if (r == null || !r.gameObject.scene.IsValid() || (cockpit.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
            r.GetSharedMaterials(materials);
            foreach (var m in materials)
                if (m != null && m.shader != null) shaders.Add(m.shader.name);
        }
        File.WriteAllText(Path.Combine(_output, "cockpit-shaders.txt"),
            $"option={original} mask={cockpit.cullingMask:X} xr={data.allowXRRendering} mode={XRSettings.stereoRenderingMode}\n" +
            string.Join("\n", shaders));
        int start = 0;
        try
        {
            yield return CompareViews(probe, width, height, "cockpitdepth",
                skip => { option.Value = skip; start = VrCamera.CockpitPostProcessingPatch.DepthOverrides; },
                skip => data.requiresDepthOption == original && (VrCamera.CockpitPostProcessingPatch.DepthOverrides > start) == skip);
            if (_surveyFailure != null) yield break;
            option.Value = true;
            data.requiresDepthOption = CameraOverrideOption.On;
            start = VrCamera.CockpitPostProcessingPatch.DepthOverrides;
            using (new RenderGraphSurvey(Path.Combine(_output, "explicit-graph.txt")))
                yield return new WaitForEndOfFrame();
            if (data.requiresDepthOption != CameraOverrideOption.On || VrCamera.CockpitPostProcessingPatch.DepthOverrides != start)
                _surveyFailure = "Lost explicit cockpit depth request.";
        }
        finally
        {
            data.requiresDepthOption = original;
            option.Value = previous;
        }
    }

    private static int _depthCopies;
    private static UniversalRenderer? _depthFormatRenderer;
    private static int _depthFormatHits;

    private static void SetSurveyDepthFormat(UniversalRenderer __instance, ref GraphicsFormat __result)
    {
        if (_depthFormatRenderer == null || __instance != _depthFormatRenderer ||
            __result != GraphicsFormat.D32_SFloat_S8_UInt) return;
        __result = GraphicsFormat.D32_SFloat;
        _depthFormatHits++;
    }

    private IEnumerator DepthFormatTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        if (main.GetUniversalAdditionalCameraData().scriptableRenderer is not UniversalRenderer world)
        { _surveyFailure = "Missing world renderer"; yield break; }
        var patch = new Harmony("novr.diagnostics.depth-format");
        patch.Patch(AccessTools.PropertyGetter(typeof(UniversalRenderer), "cameraDepthTextureFormat"),
            postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(SetSurveyDepthFormat)));
        void Apply(bool enabled)
        {
            _depthFormatRenderer = enabled ? world : null;
            _depthFormatHits = 0;
        }
        bool Valid(bool enabled)
        {
            bool valid = enabled ? _depthFormatHits >= 2 : _depthFormatHits == 0;
            _depthFormatHits = 0;
            return valid;
        }
        try { yield return CompareViews(probe, width, height, "depthformat", Apply, Valid); }
        finally
        {
            Apply(false);
            patch.UnpatchSelf();
        }
    }

    private static void CountCopy() => _depthCopies++;

    // Profile the cost of explicit depth texture requests. The camera depth
    // buffer itself is left in place, including the clipped HUD attachment.
    private IEnumerator DepthTrial(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var stack = main.GetUniversalAdditionalCameraData().cameraStack;
        var cockpit = stack.Find(c => c != null && c.name == "cockpitRenderer");
        var post = stack.Find(c => c != null && c.name == "postProcessingRenderer");
        if (cockpit == null || post == null) throw new InvalidOperationException("Missing cockpit camera stack.");
        var cockpitData = cockpit.GetUniversalAdditionalCameraData();
        var postData = post.GetUniversalAdditionalCameraData();
        var originalCockpit = cockpitData.requiresDepthOption;
        var originalPost = postData.requiresDepthOption;
        var path = Path.Combine(_output, "depth-costs.txt");
        var end = new WaitForEndOfFrame();
        var displays = new List<XRDisplaySubsystem>();
        SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        var scale = Time.timeScale;
        var patch = new Harmony("novr.diagnostics.depth-survey");
        patch.Patch(AccessTools.Method(typeof(UniversalRenderer), "CopyDepthToDepthTexture"),
            prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(CountCopy)));
        Time.timeScale = 0;
        try
        {
            foreach (var mode in new[] { "reference", "both", "both2", "reference2" })
            {
                var trial = mode is "both" or "both2";
                cockpitData.requiresDepthOption = trial ? CameraOverrideOption.Off : originalCockpit;
                postData.requiresDepthOption = trial ? CameraOverrideOption.Off : originalPost;
                yield return new WaitForSecondsRealtime(1);
                yield return end;
                var profile = new FrameProfile();
                var start = Time.realtimeSinceStartupAsDouble;
                var previous = start;
                _depthCopies = 0;
                while (previous - start < 4)
                {
                    yield return end;
                    var now = Time.realtimeSinceStartupAsDouble;
                    if (!probe.Matches(width, height, true, false))
                    {
                        _surveyFailure = $"Missing stereo views for {mode}";
                        File.AppendAllText(path, _surveyFailure + "\n");
                        yield break;
                    }
                    profile.Record((now - previous) * 1000);
                    previous = now;
                }
                File.AppendAllText(path, $"{mode} copies={_depthCopies} {profile.Report()}\n");
                if (display != null)
                    for (var eye = 0; eye < 2; eye++)
                        SaveEye(display, eye, mode);
            }
        }
        finally
        {
            Time.timeScale = scale;
            cockpitData.requiresDepthOption = originalCockpit;
            postData.requiresDepthOption = originalPost;
            patch.UnpatchSelf();
        }
    }

    private void SaveEye(XRDisplaySubsystem display, int eye, string mode, RectInt? crop = null)
    {
        var source = display.GetRenderTextureForRenderPass(eye);
        if (source == null)
        {
            _surveyFailure = $"Missing eye capture for {mode}, eye {eye}";
            return;
        }
        var previous = RenderTexture.active;
        var target = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
        var area = crop ?? new RectInt(0,0,source.width,source.height);
        var pixels = new Texture2D(area.width, area.height, TextureFormat.RGB24, false);
        try
        {
            Graphics.Blit(source, target);
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(area.x,area.y,area.width,area.height), 0, 0, false);
            File.WriteAllBytes(Path.Combine(_output, $"{mode}-eye{eye}-{Guid.NewGuid():N}.png"), pixels.EncodeToPNG());
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            Destroy(pixels);
        }
    }
}
