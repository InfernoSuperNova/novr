using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private static bool _omitTreeDraw;
    private static int _treeDrawCalls;

    private static bool TreeDrawProbe()
    {
        _treeDrawCalls++;
        return !_omitTreeDraw;
    }

    private IEnumerator TreeCosts(BenchmarkTargetProbe probe, int width, int height)
    {
        var end = new WaitForEndOfFrame();
        var detail = DetailRenderer.i;
        var args = (GraphicsBuffer)AccessTools.Field(typeof(DetailRenderer), "argBuffer").GetValue(detail);
        var trees = (TreeRenderer[])AccessTools.Field(typeof(DetailRenderer), "treeRenderers").GetValue(detail);
        var helper = (DetailRenderer.ArgBuffer)AccessTools.Field(typeof(DetailRenderer), "argHelper").GetValue(detail);
        if (trees.Length == 0 || args.stride != 20) throw new InvalidOperationException("Unexpected detail layout");
        var limits = new int[trees.Length];
        var offsets = new int[trees.Length];
        for (int i = 0; i < trees.Length; i++)
        {
            var positions = (GraphicsBuffer)AccessTools.Field(typeof(TreeRenderer), "visiblePositionBuffer").GetValue(trees[i]);
            var colors = (GraphicsBuffer)AccessTools.Field(typeof(TreeRenderer), "treeColorBuffer").GetValue(trees[i]);
            limits[i] = Math.Min(positions.count, colors.count);
            offsets[i] = checked((int)helper.GetRenderer(trees[i].ArgIndex).DrawArgs().InstanceCount().Uint);
        }

        // Read back in a separate sweep. Don't charge GPU synchronization
        // or file I/O to either of the measured rendering paths.
        using (var counts = File.CreateText(Path.Combine(_output, "tree-counts.csv")))
        {
            counts.WriteLine("frame,renderer,instances,capacity,indicesPerInstance");
            var start = Time.realtimeSinceStartupAsDouble;
            do
            {
                yield return end;
                int frame = Time.frameCount;
                var read = AsyncGPUReadback.Request(args);
                while (!read.done) yield return end;
                if (read.hasError) { _surveyFailure = "Tree argument read failed"; yield break; }
                var data = read.GetData<uint>();
                for (int i = 0; i < trees.Length; i++)
                {
                    int n = offsets[i];
                    counts.WriteLine($"{frame},{trees[i].ArgIndex},{data[n]},{limits[i]},{data[n-1]}");
                    if (data[n] > limits[i]) { _surveyFailure = "Tree buffer exceeded"; yield break; }
                }
            } while (Time.realtimeSinceStartupAsDouble - start < 6);
        }

        var patch = new Harmony("novr.diagnostics.tree-draw");
        var field = AccessTools.Field(typeof(TreeRenderer), "renderParams");
        var original = Array.ConvertAll(trees, t => (RenderParams)field.GetValue(t));
        bool shadows = Environment.GetEnvironmentVariable("NOVR_TREE_COSTS") == "shadows";
        if (shadows && Array.Exists(original, p => p.shadowCastingMode != ShadowCastingMode.On))
        { _surveyFailure = "Unexpected tree casting mode"; yield break; }
        patch.Patch(AccessTools.Method(typeof(TreeRenderer), "Render"),
            prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(TreeDrawProbe)));
        try
        {
            using var costs = File.CreateText(Path.Combine(_output, "tree-costs.txt"));
            foreach (var mode in shadows
                ? new[] { "full", "noShadows", "omit", "noShadows", "full", "omit", "full" }
                : new[] { "full", "omit", "full", "omit", "full" })
            {
                _omitTreeDraw = mode == "omit";
                if (shadows)
                    for (int i = 0; i < trees.Length; i++)
                    {
                        var rp = original[i];
                        if (mode == "noShadows") rp.shadowCastingMode = ShadowCastingMode.Off;
                        field.SetValue(trees[i], rp);
                    }
                yield return new WaitForSecondsRealtime(1);
                yield return end;
                _treeDrawCalls = 0;
                int frames = 0, first = StereoDetailFrames;
                float yawMin = 0, yawMax = 0;
                float startYaw = Mathf.Atan2(probe.Forward.x, probe.Forward.z) * Mathf.Rad2Deg;
                var profile = new FrameProfile();
                double start = Time.realtimeSinceStartupAsDouble, last = start;
                do
                {
                    yield return end;
                    var now = Time.realtimeSinceStartupAsDouble;
                    if (!probe.Matches(width, height, true, false))
                    { _surveyFailure = "Lost stereo during tree survey"; yield break; }
                    profile.Record((now-last)*1000);
                    float yaw = Mathf.DeltaAngle(startYaw, Mathf.Atan2(probe.Forward.x, probe.Forward.z) * Mathf.Rad2Deg);
                    yawMin = Mathf.Min(yawMin, yaw);
                    yawMax = Mathf.Max(yawMax, yaw);
                    last = now;
                    frames++;
                } while (last-start < 6);
                costs.WriteLine($"mode={mode} calls={_treeDrawCalls} yawSpan={yawMax-yawMin:F2} {profile.Report()}");
                costs.Flush();
                if ((Environment.GetEnvironmentVariable("NOVR_SIMULATED_MOTION") == "1" && yawMax-yawMin < 78) ||
                    _treeDrawCalls != frames * trees.Length ||
                    (StereoDetail && StereoDetailFrames-first != frames))
                { _surveyFailure = "Incomplete tree coverage"; yield break; }
            }
        }
        finally
        {
            _omitTreeDraw = false;
            patch.UnpatchSelf();
            if (shadows)
                for (int i = 0; i < trees.Length; i++)
                    if (trees[i]) field.SetValue(trees[i], original[i]);
        }
    }
}
