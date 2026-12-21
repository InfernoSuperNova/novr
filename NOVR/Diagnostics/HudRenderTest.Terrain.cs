using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NuclearOption.Effects;
using NOVR.VrCamera;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private static Action<Camera>? _holdDetailPose;
    private IEnumerator CacheRecovery(TerrainTileController controller, WaitForEndOfFrame end)
    {
        var setting = ModConfiguration.Instance.CacheTerrain;
        using var report = File.CreateText(Path.Combine(_output,"cache-recovery.txt"));
        yield return end;
        foreach (bool encoding in new[] { false,true })
        {
            setting.Value = true;
            double limit = Time.realtimeSinceStartupAsDouble + 5;
            while (encoding ? controller.Cache?.Encoding != true : controller.Cache?.Reading != true)
            {
                yield return end;
                if (Time.realtimeSinceStartupAsDouble > limit)
                    throw new InvalidOperationException($"Missing cache phase encoding={encoding}");
            }
            setting.Value = false;
            yield return end;
            if (controller.Cache != null || controller.CacheFailure != null || !CheckTileQueues(true))
                throw new InvalidOperationException("Cache cancellation failed");
            report.WriteLine(encoding ? "worker cancelled" : "readback cancelled");
        }

        // Change only a private NOVR material in the disposable test player.
        // Do not change asset data or weather in the user's game.
        Material? probe = null;
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (r.name == "NOVR terrain tile" && r.sharedMaterial.renderQueue == 2499 &&
                r.sharedMaterial != r.transform.parent.parent.GetComponent<MeshRenderer>().sharedMaterial)
            {
                probe = r.sharedMaterial;
                break;
            }
        if (!probe || !probe!.HasProperty("_snow_level")) throw new InvalidOperationException("Missing snow material");
        float prior = probe.GetFloat("_snow_level");
        try
        {
            yield return PrepareCache(controller,end,"rebuild-cache.txt");
            if (_surveyFailure != null) yield break;
            if (controller.Cache!.FarCount <= 0) throw new InvalidOperationException("Cache failed to reactivate");
            probe.SetFloat("_snow_level",prior+.01f);
            yield return end;
            if (controller.Cache != null || !CheckTileQueues(true)) throw new InvalidOperationException("Stale snow cache");
            report.WriteLine("snow change restored full terrain");
        }
        finally { probe.SetFloat("_snow_level",prior); }
        yield return PrepareCache(controller,end,"recovered-cache.txt");
        if (_surveyFailure != null) yield break;
        if (controller.Cache!.FarCount <= 0) throw new InvalidOperationException("Missing recovered cache");
        report.WriteLine("rebuilt after snow change");
        setting.Value = false;
        yield return end;
        if (controller.Cache != null || !CheckTileQueues(true)) throw new InvalidOperationException("Stale cache binding");
    }
    private IEnumerator CaptureTerrainCrossing(TerrainTileController controller, Camera main, WaitForEndOfFrame end)
    {
        var displays = new List<XRDisplaySubsystem>();
        SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        if (display == null) throw new InvalidOperationException("Missing display");
        var cache = controller.Cache!;
        MeshRenderer? changed = null;
        Material? before = null, after = null;
        var report = Path.Combine(_output,"terrain-crossing.txt");
        float previous = Time.timeScale;
        bool outbound = Environment.GetEnvironmentVariable("NOVR_TERRAIN_CROSSING") == "outbound";
        var root = main.transform.parent;
        int switchFrame = 0;
        var origin = root.position;
        var held = origin;
        bool moving = false;
        void HoldTile()
        {
            if (moving) root.position = held;
        }
        var patch = new Harmony("novr.diagnostics.terrain-departure");
        try
        {
            cache.OnSwitch = (tile,from,to) =>
            {
                if (changed) return;
                float d = Mathf.Sqrt(tile.bounds.SqrDistance(main.transform.position));
                File.AppendAllText(Path.Combine(_output,"tile-switches.txt"),$"{d:F2} {from.shader.name} to {to.shader.name}\n");
                if (to.shader.name != "Shader Graphs/TerrainShader2") return;
                var point = main.WorldToViewportPoint(tile.bounds.center);
                if (!tile.isVisible || point.z <= 0 || point.x < .03f || point.x > .97f) return;
                switchFrame = Time.frameCount;
                changed = tile;
                before = from;
                after = to;
                File.WriteAllText(report,$"distance={d:F2} center={point} from={from.shader.name} to={to.shader.name}");
            };
            Time.timeScale = 1;
            double deadline = Time.realtimeSinceStartupAsDouble + 32;
            while (!changed && controller.Cache == cache && Time.realtimeSinceStartupAsDouble < deadline)
                yield return end;
            if (!changed || controller.Cache != cache)
            {
                _surveyFailure = $"No visible terrain crossing in {cache.Switches} switches";
                yield break;
            }
            Time.timeScale = 0;
            if (outbound)
            {
                // Retrace the approach from a visible tile. A natural departure
                // on this route switches a tile entirely occluded by a ridge.
                var tile = changed!;
                origin = held = root.position;
                var eye = main.transform.position;
                var away = Vector3.ProjectOnPlane(eye-tile.bounds.ClosestPoint(eye),Vector3.up).normalized;
                moving = true;
                patch.Patch(AccessTools.Method(typeof(ShaderGlobalManager),"SetCameraPlanes"),
                    prefix: new HarmonyMethod(typeof(HudRenderTest),nameof(BeforeDetailPlanes)));
                patch.Patch(AccessTools.Method(typeof(TerrainTileController),"LateUpdate"),
                    prefix: new HarmonyMethod(typeof(HudRenderTest),nameof(BeforeCacheDistance)));
                _holdDetailPose = camera => { if (camera == main) HoldTile(); };
                Application.onBeforeRender += HoldTile;
                bool departed = false;
                cache.OnSwitch = (r,from,to) =>
                {
                    if (r != tile || departed) return;
                    float d = Mathf.Sqrt(r.bounds.SqrDistance(main.transform.position));
                    var point = main.WorldToViewportPoint(r.bounds.center);
                    File.WriteAllText(report,$"distance={d:F2} center={point} from={from.shader.name} to={to.shader.name} visible={r.isVisible} retrace=True");
                    switchFrame = Time.frameCount;
                    before = from;
                    after = to;
                    departed = true;
                };
                for (int i=0;i<200 && !departed && controller.Cache == cache;i++)
                {
                    held += away*5;
                    yield return end;
                }
                if (!departed) throw new InvalidOperationException("No outbound cache switch");
                for (int i=0;i<20;i++) yield return end;
                if (Time.frameCount != switchFrame+20 || !tile.isVisible || tile.sharedMaterial != after)
                    throw new InvalidOperationException("Lost outbound tile after retrace");
            }
            // All draws finish before the next 10-frame distance check.
            // Hold pose and change only the tile that actually crossed.
            foreach (var mode in new[] { "near", "far", "near2" })
            {
                var near = outbound ? before : after;
                var far = outbound ? after : before;
                var material = mode == "far" ? far : near;
                changed!.sharedMaterial = material;
                yield return end;
                yield return end;
                if (controller.Cache != cache || changed.sharedMaterial != material)
                    throw new InvalidOperationException("Lost crossing material");
                for (int eye=0;eye<2;eye++) SaveEye(display,eye,mode);
            }
            if (outbound)
            {
                if (changed!.forceRenderingOff) throw new InvalidOperationException("Tile already hidden");
                try
                {
                    changed.forceRenderingOff = true;
                    yield return end;
                    yield return end;
                    for (int eye=0;eye<2;eye++) SaveEye(display,eye,"absent");
                }
                finally { if (changed) changed.forceRenderingOff = false; }
            }
        }
        finally
        {
            if (outbound)
            {
                Application.onBeforeRender -= HoldTile;
                _holdDetailPose = null;
                patch.UnpatchSelf();
                if (moving) root.position = origin;
            }
            cache.OnSwitch = null;
            if (changed && after && controller.Cache == cache) changed!.sharedMaterial = after;
            Time.timeScale = previous;
        }
    }

    private IEnumerator PrepareCache(TerrainTileController controller, WaitForEndOfFrame end, string file = "terrain-cache.txt")
    {
        var path = Path.Combine(_output,file);
        ModConfiguration.Instance.CacheTerrain.Value = true;
        double start = Time.realtimeSinceStartupAsDouble, last = start, worst = 0;
        int frames = 0;
        do
        {
            yield return end;
            double now = Time.realtimeSinceStartupAsDouble;
            worst = Math.Max(worst,now-last);
            last = now;
            frames++;
            if (controller.CacheFailure != null || now-start > 30)
            {
                _surveyFailure = controller.CacheFailure ?? "Terrain cache timed out";
                File.WriteAllText(path,_surveyFailure);
                yield break;
            }
        } while (controller.Cache?.Ready != true);
        var cache = controller.Cache!;
        File.WriteAllText(path,FormattableString.Invariant($"frames={frames} elapsedMs={cache.BuildMs:F2} mainPeakMs={cache.PeakMs:F3} maxIntervalMs={worst*1000:F2} filledMin={cache.OccupiedMin} far={cache.FarCount}"));
    }
    private static void BeforeCacheDistance() => _holdDetailPose?.Invoke(APIBus.MainCamera);
    private static void BeforeDetailPlanes(Camera __0) => _holdDetailPose?.Invoke(__0);

    private IEnumerator TerrainViews(Camera main, BenchmarkTargetProbe probe, int width, int height, TerrainTileTrial trial)
    {
        var displays = new List<XRDisplaySubsystem>();
        SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        if (display == null || Environment.GetEnvironmentVariable("NOVR_TEST_ALL_TERRAIN") != "1")
        {
            _surveyFailure = "Terrain views require active XR and all quadrants";
            yield break;
        }
        var end = new WaitForEndOfFrame();
        bool stereoDetail = StereoDetail;
        var root = main.transform.parent;
        var original = root.rotation;
        var origin = root.position;
        var offset = main.transform.localPosition;
        var forward = probe.Forward;
        var rotation = original;
        var samples = probe.Descriptor.msaaSamples;
        bool placebo = Environment.GetEnvironmentVariable("NOVR_TERRAIN_PLACEBO") == "1";
        int detailFrame = -1;
        float priorAngle = 0;
        var detailVP = default(Matrix4x4);
        var patch = new Harmony("novr.diagnostics.terrain-views");
        void HoldView()
        {
            root.SetPositionAndRotation(origin, rotation);
            main.transform.localPosition = offset;
        }
        // The game's detail compute dispatch precedes onBeforeRender. Keep
        // the synthetic camera turn consistent for tree culling and both eyes.
        patch.Patch(AccessTools.Method(typeof(ShaderGlobalManager), "SetCameraPlanes"),
            prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(BeforeDetailPlanes)));
        _holdDetailPose = camera =>
        {
            if (camera != main) return;
            var direction = main.transform.forward;
            HoldView();
            priorAngle = Vector3.Angle(direction, main.transform.forward);
            detailFrame = Time.frameCount;
            detailVP = camera.cullingMatrix;
        };
        Application.onBeforeRender += HoldView;
        try
        {
            foreach (var (label, yaw, down) in new[] { ("left", -75, 25), ("right", 75, 25), ("aft", 135, 10) })
            {
                rotation = original * Quaternion.Euler(down, yaw, 0);
                var expected = rotation * Quaternion.Inverse(original) * forward;
                yield return new WaitForSecondsRealtime(2);
                yield return end;
                var left = probe.LeftVP;
                var right = probe.RightVP;
                var detail = detailVP;
                if (StereoDetail)
                {
                    ModConfiguration.Instance.StereoVegetation.Value = false;
                    yield return end;
                    yield return end;
                    yield return end;
                    if (!trial.Valid(false) || !left.Equals(probe.LeftVP) || !right.Equals(probe.RightVP))
                    {
                        _surveyFailure = "Unstable original detail control";
                        yield break;
                    }
                    for (int eye = 0; eye < 2; eye++) SaveEye(display, eye, $"{label}-stockdetail");
                    ModConfiguration.Instance.StereoVegetation.Value = stereoDetail;
                }
                foreach (var mode in new[] { "reference", "skip", "skip2", "reference2", "hidden" })
                {
                    int before = StereoDetailFrames;
                    var split = !placebo && mode.StartsWith("skip", StringComparison.Ordinal);
                    trial.Apply(split);
                    if (mode == "hidden") trial.HideSources();
                    yield return end;
                    yield return end;
                    yield return end;
                    float error = Vector3.Angle(probe.Forward, expected);
                    File.AppendAllText(Path.Combine(_output, "views.txt"),
                        $"{label} {mode} split={split} yaw={yaw} down={down} error={error:F3} forward={probe.Forward:F7} position={probe.LeftEye:F6} detailCorrection={priorAngle:F3} detailStable={detail.Equals(detailVP)}\n");
                    if (!probe.Matches(width, height, true, false) || probe.Descriptor.msaaSamples != samples ||
                        error > 1 || !left.Equals(probe.LeftVP) || !right.Equals(probe.RightVP) ||
                        detailFrame != Time.frameCount || !detail.Equals(detailVP) ||
                        (StereoDetail && StereoDetailFrames - before != 3) ||
                        (mode != "hidden" && !trial.Valid(split)))
                    {
                        _surveyFailure = $"Lost terrain, XR or pose at {label} {mode}, error={error}";
                        yield break;
                    }
                    for (int eye = 0; eye < 2; eye++) SaveEye(display, eye, $"{label}-{mode}");
                }
                trial.Apply(false);
            }
        }
        finally
        {
            Application.onBeforeRender -= HoldView;
            ModConfiguration.Instance.StereoVegetation.Value = stereoDetail;
            _holdDetailPose = null;
            patch.UnpatchSelf();
            root.SetPositionAndRotation(origin, original);
            main.transform.localPosition = offset;
            trial.Apply(false);
        }
    }

    private static bool InlandBenchmark => XrBenchmark && Environment.GetEnvironmentVariable("NOVR_INLAND") == "1";
    private static string TerrainPrefix => InlandBenchmark ? "terrain_inland1_x" : "terrain2_quadrant";
    private static int ExpectedSources => InlandBenchmark ? 16 : 4;
    // Eighteen coastal cells have no triangles in the stock Inland mesh.
    private static int ExpectedTiles => InlandBenchmark ? 558 : 576;

    private static bool TerrainRestored()
    {
        int original = 0;
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (r.name == "NOVR terrain tile") return false;
            if (r.gameObject.layer != 6 || !r.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh ||
                !filter.sharedMesh.name.StartsWith(TerrainPrefix, StringComparison.Ordinal)) continue;
            if (r.forceRenderingOff || !r.enabled || !r.TryGetComponent<MeshCollider>(out var collider) ||
                !collider.enabled) return false;
            original++;
        }
        return original == ExpectedSources;
    }

    private static bool CheckTileQueues(bool late)
    {
        int active = 0;
        foreach (var tile in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            if (tile.name != "NOVR terrain tile") continue;
            var src = tile.transform.parent.parent.GetComponent<MeshRenderer>();
            var original = src.sharedMaterial;
            var current = tile.sharedMaterial;
            if (!src.forceRenderingOff || original.renderQueue != 2000 || !tile.enabled ||
                current.shader != original.shader || current.renderQueue != (late ? 2499 : 2000) ||
                (current == original) == late) return false;
            active++;
        }
        return active == ExpectedTiles;
    }

    private IEnumerator CheckTerrainRuntime(TerrainTileController terrain, WaitForEndOfFrame end, bool startup)
    {
        var setting = ModConfiguration.Instance.TileTerrain;
        if (startup)
        {
            if (!setting.Value) { _surveyFailure = "Startup setting missing"; yield break; }
        }
        else
        {
            if (!TerrainRestored()) { _surveyFailure = "Invalid initial terrain"; yield break; }
            setting.Value = true;
            yield return end;
            yield return end;
            if (!terrain.Building) { _surveyFailure = "Terrain build did not start"; yield break; }
            setting.Value = false;
            yield return end;
            yield return end;
            if (!terrain.Idle || !TerrainRestored()) { _surveyFailure = "Failed to cancel terrain"; yield break; }
            var path = System.IO.Path.Combine(_output, "terrain-cancel.txt");
            for (int trial = 0; trial < 3; trial++)
            {
                setting.Value = true;
                double deadline = Time.realtimeSinceStartupAsDouble + 5;
                while (!terrain.Splitting && Time.realtimeSinceStartupAsDouble < deadline) yield return end;
                if (!terrain.Splitting) { _surveyFailure = "Missed terrain worker"; yield break; }
                setting.Value = false;
                yield return end;
                yield return end;
                if (!terrain.Idle || !TerrainRestored()) { _surveyFailure = "Worker cancellation failed"; yield break; }
                System.IO.File.AppendAllText(path, $"trial={trial} disposeMs={terrain.LastCancelMs:F3}\n");
            }
            setting.Value = true;
        }
        double until = Time.realtimeSinceStartupAsDouble + 15;
        while (!terrain.Ready && Time.realtimeSinceStartupAsDouble < until) yield return end;
        if (!terrain.Ready) { _surveyFailure = "Terrain did not activate"; yield break; }
        int active = 0, hidden = 0;
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            if (r.name == "NOVR terrain tile" && r.enabled && !r.forceRenderingOff) active++;
            if (r.gameObject.layer == 6 && r.forceRenderingOff && r.TryGetComponent<MeshFilter>(out var f) &&
                f.sharedMesh && f.sharedMesh.name.StartsWith(TerrainPrefix, StringComparison.Ordinal) &&
                r.TryGetComponent<MeshCollider>(out var c) && c.enabled) hidden++;
        }
        if (active != ExpectedTiles || hidden != ExpectedSources) _surveyFailure = $"Terrain active={active} original={hidden}";
    }
}
