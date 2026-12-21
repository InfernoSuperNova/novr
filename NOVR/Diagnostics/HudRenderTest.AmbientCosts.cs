using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator AmbientBlur(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var renderer = main.GetUniversalAdditionalCameraData().scriptableRenderer;
        var features = (List<ScriptableRendererFeature>)AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures")
            .GetValue(renderer);
        var ao = features.Find(f => f is ScreenSpaceAmbientOcclusion && f.isActive);
        if (!ao) { _surveyFailure = "Missing active SSAO"; yield break; }
        var settings = AccessTools.Field(ao.GetType(), "m_Settings").GetValue(ao);
        using (var log = File.CreateText(Path.Combine(_output, "ao-settings.txt")))
            foreach (var field in AccessTools.GetDeclaredFields(settings.GetType()))
                if (!field.IsStatic) log.WriteLine($"{field.Name}={field.GetValue(settings)}");
        var blur = AccessTools.Field(settings.GetType(), "BlurQuality");
        var original = blur.GetValue(settings);
        var medium = Enum.Parse(blur.FieldType, "Medium");
        if (original.ToString() != "High") { _surveyFailure = "Unexpected SSAO blur"; yield break; }
        try
        {
            yield return CompareViews(probe, width, height, "aoblur",
                use => blur.SetValue(settings, use ? medium : original),
                use => ao.isActive && Equals(blur.GetValue(settings), use ? medium : original) &&
                       !VrCamera.ClearAirOcclusionPatch.SkippingThisFrame);
        }
        finally { blur.SetValue(settings, original); }
    }

    private IEnumerator CheckClearAir(Camera camera, bool ground)
    {
        var end = new WaitForEndOfFrame();
        using (new RenderGraphSurvey(Path.Combine(_output, "clear-air-graph.txt")))
            yield return end;
        if (ground) yield break;
        var obstacle = new GameObject("NOVR proximity check") { layer = 6 };
        try
        {
            bool wide = Environment.GetEnvironmentVariable("NOVR_SIMULATED_WIDE_RIGHT") == "1";
            float clearance = VrCamera.ClearAirOcclusionPatch.Clearance;
            bool link = Environment.GetEnvironmentVariable("NOVR_SIMULATED_STEAM_LINK") == "1";
            // Measured tangents in each axis at the 100 m SSAO cutoff, plus the pose margin.
            const float tangent = 1.2795274f;
            float expected = link ? 100 * Mathf.Sqrt(1 + 2 * tangent * tangent) + 75 : 250;
            if (float.IsNaN(clearance) || (wide ? clearance < 360 || clearance > 400 : Mathf.Abs(clearance - expected) > 1))
            { _surveyFailure = $"Unexpected XR clearance {clearance}"; yield break; }
            // The wide right edge extends to tan(70 degrees) * 95 m.
            var point = wide ? new Vector3(258, 0, 95) :
                link ? new Vector3(118, 118, 95) : new Vector3(0, 0, 140);
            obstacle.transform.position = camera.transform.position + camera.transform.rotation * point;
            obstacle.AddComponent<BoxCollider>();
            Physics.SyncTransforms();
            int start = VrCamera.ClearAirOcclusionPatch.SkippedViews;
            yield return end;
            if (VrCamera.ClearAirOcclusionPatch.SkippedViews != start ||
                VrCamera.ClearAirOcclusionPatch.Status != "nearby")
            { _surveyFailure = "Near collider did not immediately restore SSAO"; yield break; }
            using (new RenderGraphSurvey(Path.Combine(_output, "nearby-graph.txt")))
                yield return end;
            obstacle.SetActive(false);
            yield return end;
            if (VrCamera.ClearAirOcclusionPatch.SkippedViews != start)
            { _surveyFailure = "Missing SSAO hold interval"; yield break; }
            yield return new WaitForSecondsRealtime(.8f);
            yield return end;
            if (VrCamera.ClearAirOcclusionPatch.SkippedViews < start + 2)
                _surveyFailure = "Failed to resume clear-air optimization";
        }
        finally { Destroy(obstacle); }
    }

    private IEnumerator AmbientControls(BenchmarkTargetProbe probe, XRDisplaySubsystem display, Action<bool> omit)
    {
        var end = new WaitForEndOfFrame();
        var inputs = probe.input;
        foreach (var mode in new[] { "normals", "depth", "depth2", "normals2", "reference3" })
        {
            omit(mode != "reference3");
            probe.ConfigureInput(mode.StartsWith("normals", StringComparison.Ordinal)
                ? ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal
                : mode == "reference3" ? inputs : ScriptableRenderPassInput.Depth);
            yield return end;
            if (mode is "depth" or "normals")
                using (new RenderGraphSurvey(Path.Combine(_output, $"{mode}-graph.txt")))
                    yield return end;
            yield return end;
            for (int eye = 0; eye < 2; eye++) SaveEye(display, eye, mode);
        }
    }

    private IEnumerator AmbientImages(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var renderer = main.GetUniversalAdditionalCameraData().scriptableRenderer;
        var features = (List<ScriptableRendererFeature>)AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures")
            .GetValue(renderer);
        var ao = features.Find(f => f is ScreenSpaceAmbientOcclusion && f.isActive);
        if (!ao) { _surveyFailure = "Missing active SSAO"; yield break; }
        if (Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "reconstruct")
        {
            var settings = AccessTools.Field(ao.GetType(), "m_Settings").GetValue(ao);
            var source = AccessTools.Field(settings.GetType(), "Source");
            var quality = AccessTools.Field(settings.GetType(), "NormalSamples");
            var original = source.GetValue(settings);
            var samples = quality.GetValue(settings);
            var depth = Enum.Parse(source.FieldType, "Depth");
            var high = Enum.Parse(quality.FieldType, "High");
            if (original.ToString() != "DepthNormals") { _surveyFailure = "Unexpected normal source"; yield break; }
            void Apply(bool reconstruct)
            {
                source.SetValue(settings, reconstruct ? depth : original);
                quality.SetValue(settings, reconstruct ? high : samples);
            }
            try
            {
                yield return CompareViews(probe, width, height, "reconstruct", Apply,
                    use => ao.isActive && Equals(source.GetValue(settings), use ? depth : original));
            }
            finally { Apply(false); }
            yield break;
        }
        var inputs = probe.input;
        try
        {
            yield return CompareViews(probe, width, height, "ambient", omit => ao.SetActive(!omit),
                omit => ao.isActive != omit);
        }
        finally
        {
            probe.ConfigureInput(inputs);
            ao.SetActive(true);
        }
    }

    // Remove the consumer first, then release each input. URP can choose
    // to retain a prepass or replace it with a copy for another consumer.
    private IEnumerator AmbientCosts(Camera main, BenchmarkTargetProbe probe, int width, int height)
    {
        var renderer = main.GetUniversalAdditionalCameraData().scriptableRenderer;
        var features = (List<ScriptableRendererFeature>)AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures")
            .GetValue(renderer);
        var ao = features.Find(f => f is ScreenSpaceAmbientOcclusion && f.isActive);
        if (!ao) { _surveyFailure = "Missing active SSAO"; yield break; }
        var settings = AccessTools.Field(ao.GetType(), "m_Settings").GetValue(ao);
        using var log = File.CreateText(Path.Combine(_output, "ambient-costs.txt"));
        foreach (var field in AccessTools.GetDeclaredFields(settings.GetType()))
            if (!field.IsStatic) log.WriteLine($"# {field.Name}={field.GetValue(settings)}");
        log.Flush();
        var end = new WaitForEndOfFrame();
        var scale = Time.timeScale;
        var inputs = probe.input;
        int samples = probe.Descriptor.msaaSamples;
        try
        {
            Time.timeScale = 0;
            foreach (string mode in new[] { "full", "normals", "depth", "free", "full", "free", "depth", "normals", "full" })
            {
                ao.SetActive(mode == "full");
                probe.ConfigureInput(mode switch
                {
                    "normals" => ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal,
                    "depth" => ScriptableRenderPassInput.Depth,
                    _ => inputs
                });
                yield return end;
                var graph = Path.Combine(_output, $"ambient-{mode}.txt");
                if (!File.Exists(graph))
                {
                    using var trace = new RenderGraphSurvey(graph);
                    yield return end;
                }
                yield return new WaitForSecondsRealtime(1);
                yield return end;
                var profile = new FrameProfile();
                int first = StereoDetailFrames, frames = 0;
                float startYaw = Mathf.Atan2(probe.Forward.x, probe.Forward.z) * Mathf.Rad2Deg;
                float min = 0, max = 0;
                double start = Time.realtimeSinceStartupAsDouble, last = start;
                do
                {
                    yield return end;
                    double now = Time.realtimeSinceStartupAsDouble;
                    if (!probe.Matches(width, height, true, false) || probe.Descriptor.msaaSamples != samples ||
                        ao.isActive != (mode == "full"))
                    { _surveyFailure = $"Lost stereo, MSAA or AO state during {mode}"; yield break; }
                    float yaw = Mathf.DeltaAngle(startYaw, Mathf.Atan2(probe.Forward.x, probe.Forward.z) * Mathf.Rad2Deg);
                    min = Mathf.Min(min, yaw);
                    max = Mathf.Max(max, yaw);
                    profile.Record((now-last)*1000);
                    last = now;
                    frames++;
                } while (last-start < 6);
                log.WriteLine($"mode={mode} yawSpan={max-min:F2} {profile.Report()}");
                log.Flush();
                if (max-min < 78 || (StereoDetail && StereoDetailFrames-first != frames))
                { _surveyFailure = $"Incomplete sweep during {mode}"; yield break; }
            }
        }
        finally
        {
            probe.ConfigureInput(inputs);
            ao.SetActive(true);
            Time.timeScale = scale;
        }
    }
}
