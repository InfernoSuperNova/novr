using System.Collections;
using System.IO;
using NOVR.VrCamera;
using UnityEngine;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    // Hold aircraft and weather steady while the simulated headset completes
    // one six-second revolution of the yaw/pitch sweep per window.
    private IEnumerator CompareCloudOrigins(BenchmarkTargetProbe probe, int width, int height, bool occlude,
        bool compareTiles, TerrainTileController? terrain)
    {
        var config = ModConfiguration.Instance;
        bool oldMono = config.MonoClouds.Value, oldFixed = config.FixedCloudSamples.Value;
        bool oldTiles = config.TileTerrain.Value;
        if (compareTiles && (!oldTiles || !terrain || !terrain!.Ready || !oldFixed))
        {
            _surveyFailure = "Terrain comparison requires active tiles and fixed cloud samples";
            yield break;
        }
        float scale = Time.timeScale;
        int samples = probe.Descriptor.msaaSamples;
        var end = new WaitForEndOfFrame();
        var intervals = new double[4096];
        var path = Path.Combine(_output, compareTiles ? "terrainorigins-costs.txt" : "cloudorigins-costs.txt");
        try
        {
            Time.timeScale = 0;
            // Reverse the order in the second half to balance drift.
            int window = 0;
            // Switch the terrain only twice, outside the timed windows.
            var order = compareTiles ? new[] { 2, 3, 1, 0, 0, 1, 3, 2 } : new[] { 0, 1, 3, 2, 2, 3, 1, 0 };
            foreach (int mode in order)
            {
                bool mono = (mode & 1) != 0, highBit = (mode & 2) != 0;
                bool stationary = compareTiles || highBit;
                bool tiled = compareTiles ? highBit : oldTiles;
                if (compareTiles && config.TileTerrain.Value != tiled)
                {
                    config.TileTerrain.Value = tiled;
                    yield return end;
                    yield return end;
                    if (tiled)
                    {
                        yield return CheckTerrainRuntime(terrain!,end,true);
                        if (_surveyFailure != null) yield break;
                    }
                    else if (!terrain!.Idle || !TerrainRestored())
                    {
                        _surveyFailure = "Original terrain was not restored";
                        yield break;
                    }
                }
                if (compareTiles && tiled && !CheckTileQueues(config.LateTerrain.Value))
                {
                    _surveyFailure = "Terrain queue did not match the active tiles";
                    yield break;
                }
                config.MonoClouds.Value = mono;
                config.FixedCloudSamples.Value = stationary;
                CloudReconstruction.ForgetHistory();
                yield return new WaitForSecondsRealtime(1.5f);
                yield return end;
                string variant = compareTiles ? (tiled ? "tiled" : "original") : (stationary ? "fixed" : "rotating");
                string name = $"origin-{++window}-{(mono ? "midpoint" : "stereo")}-{variant}";
                int masks = CockpitOcclusionPatch.Views, shared = CloudReconstruction.SharedViews;
                int commands = CloudReconstruction.Commands, count = 0;
                var profile = new FrameProfile();
                float yaw0 = Mathf.Atan2(probe.Forward.x,probe.Forward.z)*Mathf.Rad2Deg;
                float lo = 0, hi = 0;
                File.WriteAllText(Path.Combine(_output, name+"-measurement-start.txt"), name);
                double start = Time.realtimeSinceStartupAsDouble, previous = start;
                while (previous-start < 6)
                {
                    yield return end;
                    double now = Time.realtimeSinceStartupAsDouble;
                    if (!probe.Matches(width,height,true,false) || probe.Descriptor.msaaSamples != samples ||
                        (compareTiles && (tiled ? !terrain!.Ready : !terrain!.Idle)) ||
                        !probe.LeftFirst || !CloudReconstruction.RenderedPair || !CloudReconstruction.Runtime ||
                        CloudReconstruction.FixedSamples != stationary || MonoCloudTrial.Requested != mono ||
                        (MonoCloudTrial.LastPair == Time.frameCount) != mono ||
                        mono && !(Vector3.Distance(MonoCloudTrial.LastOrigin,(probe.LeftEye+probe.RightEye)*.5f) <= .002f))
                    {
                        _surveyFailure = $"Lost stereo or cloud mode during {name}";
                        yield break;
                    }
                    float yaw = Mathf.DeltaAngle(yaw0,Mathf.Atan2(probe.Forward.x,probe.Forward.z)*Mathf.Rad2Deg);
                    lo = Mathf.Min(lo,yaw);
                    hi = Mathf.Max(hi,yaw);
                    intervals[count] = (now-previous)*1000;
                    profile.Record(intervals[count++]);
                    previous = now;
                }
                if (count < 100 || hi-lo < 78 || hi-lo > 82 || CockpitOcclusionPatch.Views-masks != (occlude ? 2*count : 0) ||
                    CloudReconstruction.SharedViews-shared != count || CloudReconstruction.Commands-commands != (CloudReconstruction.AlignedDepth ? 4 : 3)*count)
                {
                    _surveyFailure = $"Unmatched workload in {name}, yaw={hi-lo:F2}, frames={count}";
                    yield break;
                }
                using var writer = File.CreateText(Path.Combine(_output,name+"-frames-ms.csv"));
                writer.WriteLine("interval_ms");
                for (int i=0;i<count;i++) writer.WriteLine(intervals[i].ToString("R",System.Globalization.CultureInfo.InvariantCulture));
                File.AppendAllText(path,$"{name} yaw={hi-lo:F2} {profile.Report()}\n");
            }
            if (!CloudReconstruction.VerifyDispatches()) _surveyFailure = "Cloud origin dispatch count mismatch";
        }
        finally
        {
            if (compareTiles) config.TileTerrain.Value = oldTiles;
            config.MonoClouds.Value = oldMono;
            config.FixedCloudSamples.Value = oldFixed;
            Time.timeScale = scale;
        }
    }
}
