using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private static bool SceneryMatches(bool active)
    {
        int originals = 0, tiles = 0;
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (r.name == "NOVR scenery tile")
            {
                if (!active || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff ||
                    !r.transform.parent.parent.GetComponent<MeshRenderer>().forceRenderingOff) return false;
                tiles++;
            }
            else if (r.gameObject.layer == 6 && r.TryGetComponent<MeshFilter>(out var f) && f.sharedMesh &&
                     f.sharedMesh.name is "terrain_inland1_roads_x1y1" or "terrain_inland1_fieldbase1")
            {
                if (r.forceRenderingOff != active || !r.enabled || !r.gameObject.activeInHierarchy) return false;
                originals++;
            }
        }
        return originals == 2 && tiles == (active ? 193 : 0);
    }

    private IEnumerator CheckSceneryStartup(VrCamera.TerrainTileController terrain, WaitForEndOfFrame end)
    {
        double until = Time.realtimeSinceStartupAsDouble + 5;
        while (!terrain.Scenery.Ready && Time.realtimeSinceStartupAsDouble < until) yield return end;
        if (!terrain.Ready || !terrain.Scenery.Ready || !SceneryMatches(true))
            _surveyFailure = "Scenery did not activate";
    }

    private IEnumerator CheckSceneryRecovery(VrCamera.TerrainTileController terrain, WaitForEndOfFrame end)
    {
        var setting = ModConfiguration.Instance.TileScenery;
        for (int i=0; i<2; i++)
        {
            setting.Value = false;
            yield return end;
            yield return end;
            if (!terrain.Ready || terrain.Scenery.Ready || terrain.Scenery.Building || !SceneryMatches(false))
            { _surveyFailure = "Scenery restoration failed"; yield break; }
            setting.Value = true;
            yield return end;
            if (!terrain.Scenery.Building) { _surveyFailure = "Scenery rebuild missing"; yield break; }
        }
        yield return CheckSceneryStartup(terrain,end);
    }

    // Diagnostic only. Omission changes the image and overdraw. Never
    // report these windows as achieved performance or as a strict bound.
    private IEnumerator SceneryCosts(BenchmarkTargetProbe probe, int width, int height, bool split)
    {
        var meshes = new HashSet<string> { "terrain_inland1_solarfarm1", "terrain_inland1_roads_x1y1", "terrain_inland1_fieldbase1" };
        bool compact = split && System.Environment.GetEnvironmentVariable("NOVR_SCENERY_SMALL")=="1";
        if (compact)
            meshes.Remove("terrain_inland1_solarfarm1");
        int expected = meshes.Count;
        var selected = new List<MeshRenderer>();
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (r.enabled && !r.forceRenderingOff && r.gameObject.layer==6 &&
                r.TryGetComponent<MeshFilter>(out var f) && f.sharedMesh && meshes.Remove(f.sharedMesh.name))
                selected.Add(r);
        if (selected.Count!=expected) { _surveyFailure = "Missing scenery meshes"; yield break; }
        float scale=Time.timeScale;
        var end = new WaitForEndOfFrame();
        using var costs = File.CreateText(Path.Combine(_output,"scenery-costs.txt"));
        using var trial = split ? new SceneryPartitionTrial() : null;
        try
        {
            Time.timeScale=0;
            if (trial!=null)
            {
                foreach (var r in selected)
                {
                    if (compact) yield return trial.AddCompact(r,costs);
                    else trial.Add(r,costs);
                    yield return end;
                }
                costs.Flush();
                if (System.Environment.GetEnvironmentVariable("NOVR_SIMULATED_MOTION")!="1")
                {
                    void Set(bool active)
                    {
                        foreach (var r in selected) r.forceRenderingOff=active;
                        trial.Apply(active);
                    }
                    yield return CompareViews(probe,width,height,"scenerytiles",Set,
                        active => trial.Valid(active) && selected.TrueForAll(r=>r && r.forceRenderingOff==active));
                    if (_surveyFailure==null)
                    {
                        var display = VrUi.HudLayerRendering.GetRunningDisplay();
                        if (display==null) { _surveyFailure="Missing scenery display"; yield break; }
                        trial.Apply(false);
                        foreach (var r in selected) r.forceRenderingOff=true;
                        for (int i=0;i<10;i++) yield return end;
                        for (int eye=0;eye<2;eye++) SaveEye(display,eye,"hidden");
                    }
                    yield break;
                }
            }
            int window=0;
            foreach (bool omit in new[] {false,true,true,false,true,false})
            {
                foreach (var r in selected) r.forceRenderingOff=omit;
                trial?.Apply(omit);
                yield return new WaitForSecondsRealtime(1);
                yield return end;
                float yaw0 = Mathf.Atan2(probe.Forward.x,probe.Forward.z)*Mathf.Rad2Deg;
                float lo=0,hi=0;
                var profile = new FrameProfile();
                string name=$"scenery{window++}";
                File.WriteAllText(Path.Combine(_output,name+"-measurement-start.txt"),name);
                double start = Time.realtimeSinceStartupAsDouble, previous=start;
                while (previous-start<6)
                {
                    yield return end;
                    var now = Time.realtimeSinceStartupAsDouble;
                    if (!probe.Matches(width,height,true,false) || !VrCamera.CloudReconstruction.RenderedPair ||
                        trial?.Valid(omit)==false)
                    { _surveyFailure="Scenery stereo mismatch"; yield break; }
                    foreach (var r in selected)
                        if (!r || !r.enabled || r.forceRenderingOff!=omit)
                        { _surveyFailure="Unexpected scenery state"; yield break; }
                    float yaw=Mathf.DeltaAngle(yaw0,Mathf.Atan2(probe.Forward.x,probe.Forward.z)*Mathf.Rad2Deg);
                    lo=Mathf.Min(lo,yaw);
                    hi=Mathf.Max(hi,yaw);
                    profile.Record((now-previous)*1000);
                    previous=now;
                }
                if (hi-lo<78 || hi-lo>82) { _surveyFailure="Incomplete scenery sweep"; yield break; }
                profile.WriteIntervals(Path.Combine(_output,name+"-frames-ms.csv"));
                costs.WriteLine($"{(split ? "split" : "omit")}={omit} yaw={hi-lo:F2} {profile.Report()}");
                costs.Flush();
            }
        }
        finally
        {
            foreach (var r in selected) if (r) r.forceRenderingOff=false;
            Time.timeScale=scale;
        }
    }
}
