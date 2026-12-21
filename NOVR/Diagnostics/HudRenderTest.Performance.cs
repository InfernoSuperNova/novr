using NOVR.VrCamera;
using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private string? _surveyFailure;

    private static bool XrBenchmark => Environment.GetEnvironmentVariable("NOVR_PERF_XR") == "1"
        && Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf";

    private static bool GroundBenchmark => XrBenchmark &&
        Environment.GetEnvironmentVariable("NOVR_PERF_GROUND") == "1";

    private sealed class BenchmarkTargetProbe : ScriptableRenderPass
    {
        internal RenderTextureDescriptor Descriptor;
        internal int Frame = -1;
        internal int Eyes;
        internal bool LeftFirst;
        internal int OpaqueRequests;
        internal float Fov;
        private int _views;
        private bool _matched;
        private Vector3 _leftEye;
        internal Vector3 LeftEye => _leftEye;
        internal Vector3 RightEye;
        internal Vector3 Forward;
        internal Matrix4x4 LeftVP, RightVP;
        internal float Separation;
        internal bool VerifyBounds;
        internal int BoundedViews;

        internal bool Matches(int width, int height, bool xr, bool pair) =>
            Frame == Time.frameCount && _matched && Descriptor.width == width && Descriptor.height == height &&
            _views == (xr || pair ? 2 : 1) && (!xr || Eyes == 3 && Separation is > .03f and < .1f);

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var data = frameData.Get<UniversalCameraData>();
            if (Frame != Time.frameCount)
            {
                OpaqueRequests = Eyes = _views = 0;
                _matched = true;
                Separation = 0;
                Descriptor = data.cameraTargetDescriptor;
            }
            _views++;
            if (data.requiresOpaqueTexture) OpaqueRequests++;
            var current = data.cameraTargetDescriptor;
            _matched &= Descriptor.width == current.width && Descriptor.height == current.height &&
                        Descriptor.msaaSamples == current.msaaSamples && Descriptor.graphicsFormat == current.graphicsFormat;
            if (data.xr.enabled)
            {
                if (_views == 1) LeftFirst = data.xr.multipassId == 0;
                Eyes |= 1 << data.xr.multipassId;
                var view = data.GetViewMatrix();
                if (data.xr.multipassId == 0) LeftVP = data.GetProjectionMatrix() * view;
                else RightVP = data.GetProjectionMatrix() * view;
                var pose = view.inverse;
                Vector3 eye = pose.GetColumn(3);
                if (VerifyBounds && ClearAirOcclusionPatch.SkippingThisFrame)
                {
                    // Compare actual URP eye matrices to the earlier XR
                    // render parameters using the known 100 m cutoff.
                    var bounds = ClearAirOcclusionPatch.ViewBounds;
                    bounds.Expand(-148f); // allow 1 m for pose and float differences
                    var projection = data.GetProjectionMatrix();
                    bool inside = bounds.Contains(eye);
                    for (int i=0; i<4; i++)
                    {
                        float x = ((i & 1)*2 - 1 + projection.m02) * 100 / projection.m00;
                        float y = ((i & 2) - 1 + projection.m12) * 100 / projection.m11;
                        inside &= bounds.Contains(pose.MultiplyPoint3x4(new Vector3(x,y,-100)));
                    }
                    if (inside) BoundedViews++;
                }
                if (_views == 1)
                {
                    _leftEye = eye;
                    Forward = -pose.GetColumn(2);
                }
                else
                {
                    RightEye = eye;
                    Separation = Vector3.Distance(_leftEye, eye);
                }
            }
            Fov = 2 * Mathf.Atan(1 / data.GetProjectionMatrix().m11) * Mathf.Rad2Deg;
            Frame = Time.frameCount;
        }
    }

    private IEnumerator BenchmarkCockpit(Aircraft aircraft)
    {
        // Keep the usual low load during mission setup. Only uncap the timed flight.
        using (var log = File.CreateText(Path.Combine(_output, "camera-stack.txt")))
        {
            foreach (var camera in Camera.allCameras)
            {
                camera.TryGetComponent<UniversalAdditionalCameraData>(out var data);
                log.WriteLine($"{camera.name} {data?.renderType} {camera.pixelWidth}x{camera.pixelHeight} " +
                    $"mask={camera.cullingMask:X8} shadows={data?.renderShadows} post={data?.renderPostProcessing} " +
                    $"color={data?.requiresColorTexture} depth={data?.requiresDepthTexture} " +
                    $"target={camera.targetTexture?.name ?? "screen"}");
            }
        }
        var xr = XrBenchmark;
        var ground = GroundBenchmark;
        bool clearAir = xr && Environment.GetEnvironmentVariable("NOVR_CLEAR_AIR") == "1";
        if (clearAir) ModConfiguration.Instance.ClearAirOcclusion.Value = true;
        string? seaMode = Environment.GetEnvironmentVariable("NOVR_LOW_SEA");
        if (seaMode != null && (!clearAir || ground || !InlandBenchmark ||
            Environment.GetEnvironmentVariable("NOVR_PERF_WATER") != "1" || seaMode is not ("reference" or "vertical")))
            throw new InvalidOperationException("Expected low sea air start and clear-air mode");
        ClearAirOcclusionPatch.ForceRadialSeaForTest = seaMode == "reference";
        var lowInland = Environment.GetEnvironmentVariable("NOVR_LOW_INLAND");
        var margins = lowInland == "bounds" && Environment.GetEnvironmentVariable("NOVR_AO_MARGINS") == "1"
            ? new System.Collections.Generic.List<(int frame, string full, string half, string zero,
                string surface, string other, string corners)>(1024) : null;
        if (lowInland != null && (!clearAir || ground || !InlandBenchmark || seaMode != null ||
            Environment.GetEnvironmentVariable("NOVR_PERF_WATER") == "1" || lowInland is not ("sphere" or "bounds")))
            throw new InvalidOperationException("Expected airborne Inverno clearance test");
        ClearAirOcclusionPatch.ForceSphereForTest = lowInland == "sphere";
        bool copyWorld = Environment.GetEnvironmentVariable("NOVR_WORLD_COPY") == "1";
        if (copyWorld && !clearAir) throw new InvalidOperationException("World depth copy requires clear air");
        if (xr && ModConfiguration.Instance.CopyWorldDepth.Value != copyWorld)
            throw new InvalidOperationException("Unexpected startup world depth setting");
        bool occlude = xr && Environment.GetEnvironmentVariable("NOVR_COCKPIT_OCCLUSION") == "1" &&
                       Environment.GetEnvironmentVariable("NOVR_PERF_REFERENCE") != "1";
        bool noPanel = Environment.GetEnvironmentVariable("NOVR_EXPECT_NO_PANEL") == "1";
        if (noPanel && (!occlude || !copyWorld))
            throw new InvalidOperationException("Panel fallback test requires occlusion and world copy");
        if (xr) ModConfiguration.Instance.CockpitOcclusion.Value = occlude;
        bool skipDepth = xr && Environment.GetEnvironmentVariable("NOVR_SKIP_COCKPIT_DEPTH") == "1" &&
                         Environment.GetEnvironmentVariable("NOVR_PERF_REFERENCE") != "1";
        if (xr) ModConfiguration.Instance.SkipCockpitDepthCopy.Value = skipDepth;
        var level = LevelInfo.i;
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_OVERCAST") == "1") level.conditions = .72f;
        var night = Environment.GetEnvironmentVariable("NOVR_PERF_NIGHT") == "1";
        if (night) level.SetTimeOfDay(0f);
        var moving = xr && Environment.GetEnvironmentVariable("NOVR_SIMULATED_MOTION") == "1";
        if (moving && Environment.GetEnvironmentVariable("NOVR_STACK_TRIAL") == "1")
        {
            Finish(false, "Frozen stack image comparisons require a stationary headset.");
            yield break;
        }
        var main = xr ? APIBus.MainCamera : SceneSingleton<CameraStateManager>.i.mainCamera;
        if (main == null || xr && !UnityEngine.XR.XRSettings.enabled)
        {
            Finish(false, "Missing main camera or OpenXR session.");
            yield break;
        }
        if (Environment.GetEnvironmentVariable("NOVR_TEST_VULKAN") == "1" &&
            SystemInfo.graphicsDeviceType != GraphicsDeviceType.Vulkan)
        {
            Finish(false, $"Requested Vulkan but Unity selected {SystemInfo.graphicsDeviceType}.");
            yield break;
        }
        // The launcher creates a private config. The reference uses the same
        // plugin binary, tracking, HUD, and cockpit with just these changes off.
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_REFERENCE") == "1")
        {
            ModConfiguration.Instance.SkipWorldColorCopy.Value = false;
            ModConfiguration.Instance.SkipEmptyDecals.Value = false;
            ModConfiguration.Instance.MergeCockpitPostProcessing.Value = false;
        }
        if (xr && (Environment.GetEnvironmentVariable("NOVR_PERF_REFERENCE") == "1" ||
                   Environment.GetEnvironmentVariable("NOVR_TEST_FULL_CLOUDS") == "1" ||
                   Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "regions"))
            ModConfiguration.Instance.CropCloudViewport.Value = false;
        using var shadows = xr && Environment.GetEnvironmentVariable("NOVR_SHADOW_SURVEY") == "1"
            && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") is not ("cascades" or "nearshadow" or "caster")
            ? new ShadowSurvey(main) : null;
        using var stereo = !xr && Environment.GetEnvironmentVariable("NOVR_PERF_STEREO") == "1"
            ? new StereoBenchmark(main) : null;
        var initialQueue = QualitySettings.maxQueuedFrames;
        if (xr && Environment.GetEnvironmentVariable("NOVR_TEST_QUEUE_ONE") == "1")
            QualitySettings.maxQueuedFrames = 1;
        _benchmark = true;
        var end = new WaitForEndOfFrame();
        var runtimeMode = Environment.GetEnvironmentVariable("NOVR_TERRAIN_RUNTIME");
        var runtimeTiles = xr && runtimeMode is "1" or "startup";
        bool scenery = Environment.GetEnvironmentVariable("NOVR_SCENERY_RUNTIME") == "startup";
        if (scenery && (!runtimeTiles || Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") is not (null or "xrmesh" or "terrainnormals" or "terraindepth" or "solartiles" or "terrainfilter" or "terraincache" or "terrainfar" or "worldcopy" or "clearair" or "cloudquality" or "cloudhistory")))
            throw new InvalidOperationException("Scenery runtime requires a standalone terrain run");
        var terrain = runtimeTiles ? FindFirstObjectByType<VrCamera.TerrainTileController>() : null;
        if (runtimeTiles)
        {
            if (!terrain || (runtimeMode == "1" && !terrain!.Idle) ||
                Environment.GetEnvironmentVariable("NOVR_TEST_TILES") != null ||
                Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") is "tiles" or "tileviews")
            {
                Finish(false, "Missing or conflicting terrain controller");
                yield break;
            }
            yield return CheckTerrainRuntime(terrain!, end, runtimeMode == "startup");
            if (scenery && _surveyFailure == null) yield return CheckSceneryStartup(terrain!, end);
            if (_surveyFailure != null)
            {
                Finish(false, _surveyFailure);
                yield break;
            }
        }
        var solarMode = Environment.GetEnvironmentVariable("NOVR_SOLAR_RUNTIME");
        var solar = solarMode == null ? null : terrain!.Solar;
        if (solar != null)
        {
            double until = Time.realtimeSinceStartupAsDouble+8;
            while (!solar.Ready && Time.realtimeSinceStartupAsDouble < until) yield return end;
            if (!solar.Ready || solar.SolarSet!.TriangleCount != 522338)
                { Finish(false,"Solar partition unavailable"); yield break; }
            solar.PreviewOriginal = solarMode == "reference";
            solar.SolarSet.Apply(!solar.PreviewOriginal);
            yield return new WaitForSecondsRealtime(1);
            yield return end;
        }
        bool liveCoverage = moving && Environment.GetEnvironmentVariable("NOVR_COCKPIT_COVERAGE") == "1";
        if (liveCoverage && (!xr || occlude ||
            Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") is not (null or "" or "cloudhistory")))
        {
            Finish(false, "Live coverage requires moving XR without a panel mask or frozen survey.");
            yield break;
        }
        if (xr) ModConfiguration.Instance.CockpitCoverage.Value = liveCoverage;
        bool vortexBypass = liveCoverage && aircraft.definition.name == "SmallFighter1";
        if (vortexBypass) liveCoverage = false;
        var coverage = liveCoverage ? VrCamera.CockpitCoveragePass.Instance : null;
        var liveMode = Environment.GetEnvironmentVariable("NOVR_REBUILD_LIVE");
        var maskMode = Environment.GetEnvironmentVariable("NOVR_CLOUD_MASK_LIVE");
        if (maskMode != null && (maskMode is not ("reference" or "active") || !liveCoverage ||
            liveMode != null || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOVR_TEST_CLOUD_SPACING"))))
        {
            Finish(false, "Cloud mask comparison requires moving cockpit coverage without other cloud trials");
            yield break;
        }
        using var cloudMask = maskMode == null ? null : new CloudMaskTrial();
        cloudMask?.Apply(maskMode == "active");
        if (liveMode != null && (liveMode is not ("reference" or "active") || !xr || !moving ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOVR_TEST_CLOUD_SPACING"))))
        {
            Finish(false, "Cloud reconstruction needs a separate moving XR comparison.");
            yield break;
        }
        using var order = liveMode != null && Environment.GetEnvironmentVariable("NOVR_TREE_EARLY") == "1"
            ? new TreeOrderTrial(_output) : null;
        order?.Apply(true);
        var spacing = Environment.GetEnvironmentVariable("NOVR_TEST_CLOUD_SPACING");
        bool packedSpacing = Environment.GetEnvironmentVariable("NOVR_CLOUD_RUNTIME") == "active";
        var spacingSurvey = Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY");
        if (spacing != null && (!xr || !moving || (!string.IsNullOrEmpty(spacingSurvey) &&
            !(packedSpacing && spacingSurvey == "cloudhistory"))))
        {
            Finish(false, "Cloud spacing comparison requires a separate moving XR run");
            yield break;
        }
        using var cloudTrial = spacing == null ? null : new CloudSpacingRun(spacing, packedSpacing);
        bool stereoDetail = xr && Environment.GetEnvironmentVariable("NOVR_STEREO_DETAIL") == "1";
        if (xr && StereoDetail != stereoDetail)
        {
            Finish(false, "Unexpected startup vegetation setting");
            yield break;
        }
        yield return new WaitForSecondsRealtime(4);
        yield return end;
        var probe = new BenchmarkTargetProbe { renderPassEvent = RenderPassEvent.BeforeRenderingOpaques };
        void Observe(ScriptableRenderContext context, Camera camera)
        {
            if (camera == main) camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(probe);
        }
        RenderPipelineManager.beginCameraRendering += Observe;
        yield return end;
        var descriptor = probe.Descriptor;
        var windowWidth = int.Parse(Environment.GetEnvironmentVariable("NOVR_WINDOW_WIDTH") ?? "3036");
        var windowHeight = int.Parse(Environment.GetEnvironmentVariable("NOVR_WINDOW_HEIGHT") ?? "3036");
        var width = xr ? int.Parse(Environment.GetEnvironmentVariable("NOVR_EXPECT_EYE_SIZE") ??
            Environment.GetEnvironmentVariable("NOVR_SIMULATED_EYE_SIZE") ?? "3036") : windowWidth;
        var height = xr ? width : windowHeight;
        if (Screen.width != windowWidth || Screen.height != windowHeight)
        {
            RenderPipelineManager.beginCameraRendering -= Observe;
            Finish(false, $"Expected window {windowWidth}x{windowHeight}, got {Screen.width}x{Screen.height}.");
            yield break;
        }
        var target = $"window {Screen.width}x{Screen.height}, URP {descriptor.width}x{descriptor.height}, RT max {RTHandles.maxWidth}x{RTHandles.maxHeight}, " +
                     $"opaque requests {probe.OpaqueRequests}, queue {initialQueue}->{QualitySettings.maxQueuedFrames}, MSAA {descriptor.msaaSamples}, {descriptor.graphicsFormat}, FOV {probe.Fov:F1}, XR eye mask {probe.Eyes}, XR separation {probe.Separation:F4}m{stereo}";
        if (!probe.Matches(width, height, xr, stereo != null) || stereo?.Complete == false)
        {
            RenderPipelineManager.beginCameraRendering -= Observe;
            Finish(false, $"Expected main view {width}x{height}, got {target}.");
            yield break;
        }
        using var rebuild = liveMode == null ? null : new CloudReconstruction(_output, descriptor);
        bool reconstruct = liveMode == "active";
        rebuild?.Select(reconstruct);
        if (rebuild != null)
        {
            yield return new WaitForSecondsRealtime(2);
            yield return end;
        }
        string? cloudMode = Environment.GetEnvironmentVariable("NOVR_CLOUD_RUNTIME");
        var horizontal = Environment.GetEnvironmentVariable("NOVR_TEST_HORIZONTAL_SKY");
        if (horizontal != null && (horizontal is not ("paired" or "active" or "fallback") || cloudMode != "active" ||
            Environment.GetEnvironmentVariable("NOVR_SIMULATED_WIDE_RIGHT") != "1"))
            throw new InvalidOperationException("Expected active wide-right cloud test");
        if (horizontal != null && (!ModConfiguration.Instance.HorizontalCloudSharing.Value ||
            !CloudReconstruction.FullGrid || CloudReconstruction.HorizontalEnabled != (horizontal != "fallback")))
            throw new InvalidOperationException("Unexpected horizontal cloud support");
        int expectedShared = 0;
        int stockCloudPairs = 0;
        bool runtimeClouds = cloudMode is "active" or "restart" or "loss";
        if (cloudMode is "restart" or "loss")
        {
            var option = ModConfiguration.Instance.ReconstructClouds;
            bool valid = CloudReconstruction.VerifyDispatches();
            var starts = CloudController.Starts;
            var stops = CloudController.Stops;
            if (valid && cloudMode == "loss") CloudReconstruction.SimulateLostDepth();
            if (cloudMode == "restart") option.Value = false;
            yield return end;
            valid &= !CloudReconstruction.Runtime && !CloudReconstruction.Enabled && CloudController.Stops == stops + 1;
            option.Value = true;
            for (int i=0; i<8; i++) yield return end;
            if (!valid || CloudController.Starts != starts+1 || !CloudReconstruction.VerifyDispatches())
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, $"Cloud lifecycle failed ({cloudMode}, starts={CloudController.Starts}, stops={CloudController.Stops})");
                yield break;
            }
        }
        // Timer allocation requires the active native cloud context. Wait
        // for runtime initialization and any simulated restarts first.
        bool profileGpu = Environment.GetEnvironmentVariable("NOVR_GPU_TIMERS") == "1";
        bool stockTimers = profileGpu && Environment.GetEnvironmentVariable("NOVR_GPU_STOCK") == "1";
        if (stockTimers && (!xr || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 ||
            liveMode != null || cloudMode != null || CloudReconstruction.Enabled))
            throw new InvalidOperationException("Stock GPU timing requires unmodified D3D11 XR clouds");
        if (profileGpu && !stockTimers && !(reconstruct || cloudMode == "active" && CloudReconstruction.Enabled))
            throw new InvalidOperationException("GPU timers require active cloud reconstruction");
        bool traceGpu = xr && Directory.Exists(Path.Combine(_output, "ngfx"));
        using var timers = profileGpu ? new GpuPassSurvey(main, traceGpu, stockTimers) : null;
        var tileMode = Environment.GetEnvironmentVariable("NOVR_TEST_TILES");
        using var liveTiles = xr && tileMode is ("reference" or "split") ? new TerrainTileTrial() : null;
        var split = tileMode == "split";
        if (liveTiles != null)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY")))
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, "Run live tiles separately from frozen surveys.");
                yield break;
            }
            // Both arms pay the same setup and hold the same meshes throughout timing.
            yield return liveTiles.Build(_output, probe.LeftVP, probe.RightVP);
            liveTiles.Apply(split);
            yield return new WaitForSecondsRealtime(4);
            yield return end;
        }
        var initialYaw = Mathf.Atan2(probe.Forward.x, probe.Forward.z) * Mathf.Rad2Deg;
        float minYaw = 0, maxYaw = 0;
        float minElevation = 90, maxElevation = -90;
        bool lookingDown = xr && Environment.GetEnvironmentVariable("NOVR_SIMULATED_LOOK_DOWN") == "1";
        var intervals = new double[16384];
        bool sustained = Environment.GetEnvironmentVariable("NOVR_SUSTAINED") == "1";
        var routeSamples = sustained ? new (int frame, Vector3 position, Vector3 look)[intervals.Length] : null;
        var descent = seaMode == null && lowInland == null ? null : new (int frame, float height, float radial, float vertical, string status, bool skip)[intervals.Length];
        var details = xr && Environment.GetEnvironmentVariable("NOVR_DETAIL_SURVEY") == "1"
            ? new DetailSurvey(intervals.Length) : null;
        var profile = new FrameProfile(gpuTails: true);
        bool shading = Environment.GetEnvironmentVariable("NOVR_TERRAIN_SHADING") == "1";
        bool distanceProbe = Environment.GetEnvironmentVariable("NOVR_TERRAIN_DISTANCE") == "1";
        if (distanceProbe && (!shading || !scenery || Environment.GetEnvironmentVariable("NOVR_LATE_TERRAIN") != "1"))
            throw new InvalidOperationException("Distance probe requires shading, live scenery and late terrain");
        if (shading && (!runtimeTiles || timers == null || !moving))
            throw new InvalidOperationException("Terrain survey requires active tiles, motion and timestamps");
        var terrainOrder = Environment.GetEnvironmentVariable("NOVR_TERRAIN_ORDER");
        var queueTest = Environment.GetEnvironmentVariable("NOVR_LATE_TERRAIN");
        bool privateOrder = queueTest == "1";
        var liveLod = Environment.GetEnvironmentVariable("NOVR_LOD_RUNTIME");
        bool expectLod = liveLod == "active";
        if (liveLod != null)
        {
            // Startup cache materials can have a different shader. Verify the
            // live selection, then restore base materials for the queue test.
            var startup = terrain!.Cache;
            if (startup == null || !startup.Ready || !startup.VerifyLods(main,expectLod,expectLod))
            {
                Finish(false,"Invalid startup terrain cache or geometry");
                yield break;
            }
            if (expectLod)
            {
                var geometry = ModConfiguration.Instance.DistantTerrainLod;
                geometry.Value = false;
                yield return end;
                yield return end;
                if (!startup.VerifyLods(main,true,false))
                {
                    Finish(false,"Failed to disable distant terrain geometry");
                    yield break;
                }
                geometry.Value = true;
                yield return end;
                yield return end;
                if (!startup.VerifyLods(main,true,true))
                {
                    Finish(false,"Failed to re-enable distant terrain geometry");
                    yield break;
                }
            }
            ModConfiguration.Instance.CacheTerrain.Value = false;
            yield return end;
            yield return end;
            if (terrain.Cache != null || !CheckTileQueues(true))
            {
                Finish(false,"Terrain cache startup rollback failed");
                yield break;
            }
        }
        if (shading && queueTest != null)
        {
            if (!privateOrder || !CheckTileQueues(true)) throw new InvalidOperationException("Expected late terrain");
        }
        else if (queueTest != null)
        {
            var setting = ModConfiguration.Instance.LateTerrain;
            if (!runtimeTiles || shading || terrainOrder != null || setting.Value != privateOrder ||
                !CheckTileQueues(privateOrder)) throw new InvalidOperationException("Unexpected startup terrain order");
            setting.Value = !privateOrder;
            yield return end;
            yield return end;
            if (!CheckTileQueues(!privateOrder)) throw new InvalidOperationException("Terrain order toggle failed");
            setting.Value = privateOrder;
            yield return new WaitForSecondsRealtime(1);
            yield return end;
            if (!CheckTileQueues(privateOrder)) throw new InvalidOperationException("Terrain order restore failed");
        }
        bool lateOrder = terrainOrder == "late";
        if (terrainOrder != null && (shading || !runtimeTiles || !moving || terrainOrder is not ("late" or "normal")))
            throw new InvalidOperationException("Unexpected terrain order probe setup");
        using var materials = shading || terrainOrder != null ? new TerrainShadingProbe(_output, expectedTiles: ExpectedTiles, startLate: privateOrder, distanceCamera: distanceProbe ? main : null) : null;
        if (terrainOrder != null)
        {
            materials!.Apply(lateOrder);
            yield return new WaitForSecondsRealtime(1);
            yield return end;
            if (!materials.Valid(lateOrder)) throw new InvalidOperationException("Lost terrain material before timing");
        }
        var bakeMode = Environment.GetEnvironmentVariable("NOVR_BAKE_LIVE");
        var cacheMode = Environment.GetEnvironmentVariable("NOVR_TERRAIN_CACHE");
        TerrainColourCache? cache = null;
        if (cacheMode != null)
        {
            if (!InlandBenchmark || !privateOrder || !runtimeTiles || bakeMode != null || materials != null ||
                cacheMode is not ("reference" or "active"))
                throw new InvalidOperationException("Cache needs late Inverno terrain");
            terrain!.PreviewOriginal = cacheMode == "reference";
            yield return PrepareCache(terrain, end);
            if (_surveyFailure != null) { Finish(false,_surveyFailure); yield break; }
            cache = terrain.Cache;
        }
        bool useBake = bakeMode == "active";
        if (bakeMode != null && (bakeMode is not ("reference" or "active") || !moving || !privateOrder ||
            !scenery || !InlandBenchmark || materials != null || Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") != null ||
            Environment.GetEnvironmentVariable("NOVR_TERRAIN_BAKE") != "1"))
            throw new InvalidOperationException("Live bake requires moving Inverno with scenery and late terrain");
        using var bake = bakeMode == null ? null : new TerrainShadingProbe(_output, expectedTiles: ExpectedTiles,
            startLate: true, farView: main);
        if (bake != null)
        {
            bake.Apply(useBake);
            yield return new WaitForSecondsRealtime(1);
            yield return end;
            if (!bake.Valid(useBake)) throw new InvalidOperationException("Missing terrain bake before timing");
        }
        if (liveLod != null && (cache == null || !cache.VerifyLods(main, expectLod, expectLod)))
        {
            Finish(false,"Terrain LOD startup failed");
            yield break;
        }
        var lodMode = Environment.GetEnvironmentVariable("NOVR_DISTANT_LOD");
        bool tracking = lodMode == "tracking";
        var lodStart = tracking ? main.transform.GlobalPosition().AsVector3() : Vector3.zero;
        bool lodFlight = tracking || lodMode is "active" or "control";
        if (lodFlight)
        {
            if (!liveCoverage || cache == null || !moving) throw new InvalidOperationException("Expected combined flight");
            File.WriteAllText(Path.Combine(_output,"lod.txt"),TerrainLodTrial.Prepare(main));
            if (tracking) TerrainLodTrial.StartTracking(cache,main);
            else TerrainLodTrial.Apply(lodMode=="active");
            yield return new WaitForSecondsRealtime(1);
            yield return end;
            if (!(tracking ? TerrainLodTrial.CheckTracking(main) : TerrainLodTrial.Check(main,lodMode=="active"))) throw new InvalidOperationException("LOD start");
        }
        bool hiddenTrial = Environment.GetEnvironmentVariable("NOVR_HIDDEN_AREA") == "paired";
        using var hidden = hiddenTrial ? new HiddenAreaTrial() : null;
        if (hidden != null)
            for (int i=0;i<6;i++) yield return end;
        var matchRoute = Environment.GetEnvironmentVariable("NOVR_MATCH_ROUTE") == "1";
        bool matchLevel = matchRoute && sustained && moving &&
            Environment.GetEnvironmentVariable("NOVR_SIMULATED_LOOK_DOWN") == "0";
        using var canvasProbe = Environment.GetEnvironmentVariable("NOVR_CPU_CANVAS") == "1" ? new CanvasSurvey() : null;
        using var loop = Environment.GetEnvironmentVariable("NOVR_CPU_LOOP") == "1" ? new PlayerLoopSurvey() : null;
        // Warm instrumentation before fixing either the aircraft position or
        // the head sweep. Eight live frames can move the aircraft over 10 m.
        if (loop != null)
            for (int i=0;i<8;i++) yield return end;
        TerrainDepth.SkipCullingForTest = Environment.GetEnvironmentVariable("NOVR_TEST_ALL_PRIMES") == "1";
        if (matchRoute)
        {
            if (!InlandBenchmark || ground || seaMode != null ||
                lookingDown && (!sustained || Environment.GetEnvironmentVariable("NOVR_INLAND_CLOSE") != "1") ||
                Environment.GetEnvironmentVariable("NOVR_PERF_WATER") == "1")
                throw new InvalidOperationException("Matched route requires an Inverno land air start");
            yield return AlignRoute(aircraft);
        }
        if (lookingDown || matchLevel)
        {
            // Simulated tracking uses wall time. Hold physics at the route
            // checkpoint until the same half of the six-second sweep arrives.
            var scale = Time.timeScale;
            var deadline = Time.realtimeSinceStartupAsDouble + (matchRoute ? 10 : 7);
            // Carrier spawns can face opposite directions. Select the same
            // side of the sweep relative to the aircraft on either heading.
            var heading = Vector3.ProjectOnPlane(aircraft.cockpit.rb.transform.forward, Vector3.up).normalized;
            var left = Vector3.Cross(heading, Vector3.up);
            try
            {
                if (matchRoute) Time.timeScale = 0;
                if (matchLevel)
                {
                    // Cross the nose from right to left, once per six-second cycle.
                    while (Vector3.Dot(probe.Forward, left) > -.25f &&
                           Time.realtimeSinceStartupAsDouble < deadline) yield return end;
                    while (Vector3.Dot(probe.Forward, left) < 0 &&
                           Time.realtimeSinceStartupAsDouble < deadline) yield return end;
                }
                else do
                {
                    while (probe.Forward.y > -.7f && Time.realtimeSinceStartupAsDouble < deadline) yield return end;
                    while (probe.Forward.y < -.58f && Time.realtimeSinceStartupAsDouble < deadline) yield return end;
                }
                // Both rising crossings look left. Only one looks forward.
                while (matchRoute && (Vector3.Dot(probe.Forward, left) < .65f ||
                       Vector3.Dot(probe.Forward, heading) < .1f) &&
                       Time.realtimeSinceStartupAsDouble < deadline);
            }
            finally
            {
                if (matchRoute) Time.timeScale = scale;
            }
            if (Time.realtimeSinceStartupAsDouble >= deadline ||
                matchRoute && Math.Abs(Time.fixedTimeAsDouble - _airStartTime - 15) > .1)
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, $"Missed simulated sweep checkpoint, level={matchLevel}, forward {probe.Forward}");
                yield break;
            }
        }
        using var submission = Environment.GetEnvironmentVariable("NOVR_TEST_SUBMISSION") == "1"
            ? new TerrainSubmissionSurvey(cache ?? throw new InvalidOperationException("Missing cache")) : null;
        bool monoTrial = Environment.GetEnvironmentVariable("NOVR_MONO_CLOUDS") == "1";
        bool expectMono = monoTrial && Environment.GetEnvironmentVariable("NOVR_SIMULATED_WIDE_RIGHT") != "1";
        int monoStart = MonoCloudTrial.Pairs;
        float midpointError = 0;
        int initialShared = CloudReconstruction.SharedViews;
        int initialCommands = CloudReconstruction.Commands;
        using var worldCosts = Environment.GetEnvironmentVariable("NOVR_WORLD_COSTS") is "1" or "solar" or "depth" or "combined"
            ? new WorldCosts(_output) : null;
        int terrainDepthStart = TerrainDepth.Views;
        int depthCandidates = TerrainDepth.Candidates, depthSubmitted = TerrainDepth.Submitted;
        bool packTrial = Environment.GetEnvironmentVariable("NOVR_TERRAIN_PACK") == "paired";
        bool mixPacking = packTrial && moving;
        bool nearTrial = Environment.GetEnvironmentVariable("NOVR_NEAR_MATERIAL") == "paired";
        if (nearTrial && (cache == null || cacheMode != "active" || !moving || timers == null ||
                          ModConfiguration.Instance.PrimeTerrain.Value || packTrial || horizontal != null ||
                          submission != null || Environment.GetEnvironmentVariable("NOVR_INLAND_CLOSE") != "1"))
            throw new InvalidOperationException("Near material trial needs isolated moving close terrain, active cache, timers and no priming");
        var filterMode = Environment.GetEnvironmentVariable("NOVR_DETAIL_FILTER");
        if (filterMode != null && (cacheMode != "active" || cache == null || !moving || timers == null ||
                                   packTrial || nearTrial || horizontal != null || submission != null || worldCosts != null))
            throw new InvalidOperationException("Detail filtering needs moving cached terrain with isolated pass timers");
        using var filter = filterMode == null ? null : new TerrainFilterSurvey(cache!.SurveySources(),filterMode);
        bool normalTrial = Environment.GetEnvironmentVariable("NOVR_NORMAL_TRIAL") == "paired";
        if (normalTrial && (cacheMode != "active" || cache == null || !moving || timers == null ||
                            packTrial || nearTrial || filter != null || horizontal != null || submission != null ||
                            worldCosts != null || traceGpu || lowInland != "bounds"))
            throw new InvalidOperationException("Normal trial requires isolated cached low flight with timers");
        var normalSetting = ModConfiguration.Instance.SimplifyTerrainNormals;
        var normalEnabled = Environment.GetEnvironmentVariable("NOVR_TERRAIN_NORMALS") == "1";
        if (normalSetting.Value != normalEnabled || normalEnabled && (normalTrial || cacheMode != "active"))
            throw new InvalidOperationException("Unexpected terrain normal setting");
        if (packTrial && (!TerrainPackTrial.Valid(false) || (moving && timers == null)))
            throw new InvalidOperationException("Missing terrain packing control or GPU timers");
        bool coverageTrial = Environment.GetEnvironmentVariable("NOVR_COCKPIT_COVERAGE") == "paired";
        if (coverageTrial && (!moving || !xr || timers == null || occlude || !normalEnabled ||
            lowInland != "bounds" || traceGpu || filter != null || packTrial || nearTrial ||
            horizontal != null || submission != null || worldCosts != null || Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") != null))
            throw new InvalidOperationException("Coverage trial requires isolated moving low terrain with simplified normals");
        bool bumpTrial = Environment.GetEnvironmentVariable("NOVR_NEAR_MATERIAL") == "bump";
        bool rangeTrial = Environment.GetEnvironmentVariable("NOVR_NEAR_MATERIAL") == "range";
        bool forwardTrial = rangeTrial || bumpTrial || Environment.GetEnvironmentVariable("NOVR_NEAR_MATERIAL") == "forward";
        bool CheckMaterial(bool cheap, bool apply) => rangeTrial
            ? cache!.SurveyRange(main,cheap,apply) : bumpTrial
            ? cache!.SurveyBump(cheap,apply) : cache!.SurveyForward(cheap,apply);
        if (forwardTrial && (!liveCoverage || !normalEnabled || !ModConfiguration.Instance.PrimeTerrain.Value ||
            lowInland != "bounds" || traceGpu || filter != null || packTrial || horizontal != null ||
            submission != null || worldCosts != null || timers == null || cache == null || !CheckMaterial(false,false)))
            throw new InvalidOperationException("Forward trial requires active cockpit coverage, terrain priming and split materials");
        if (hiddenTrial && (!liveCoverage || !normalEnabled || !ModConfiguration.Instance.PrimeTerrain.Value ||
            lowInland != "bounds" || traceGpu || filter != null || packTrial || horizontal != null ||
            submission != null || worldCosts != null || timers == null || nearTrial || forwardTrial))
            throw new InvalidOperationException("Hidden trial requires isolated combined cockpit and terrain");
        if (sustained)
        {
            // The cleanup checks turn some optimizations off before exit.
            using var snapshot = File.CreateText(Path.Combine(_output,"performance-settings.txt"));
            snapshot.WriteLine("[Performance]");
            foreach (var pair in ModConfiguration.Instance.Config)
                if (pair.Key.Section == "Performance")
                    snapshot.WriteLine($"{pair.Key.Key} = {pair.Value.GetSerializedValue()}");
        }
        using var ambientDepth = Environment.GetEnvironmentVariable("NOVR_AO_DEPTH") == "1" && matchRoute && lookingDown
            ? new AmbientDepth(_output,width,height) : null;
        hidden?.Bind(main);
        int trialViews = CockpitCoveragePass.Instance.Views;
        timers?.Arm();
        canvasProbe?.Start();
        File.WriteAllText(Path.Combine(_output, "measurement-start.txt"), "live cockpit");
        var shared = VrUi.HudLayerRendering.SplitCullHits;
        var coverageStart = CockpitCoveragePass.Instance.Views;
        var maskedStart = VrCamera.CockpitOcclusionPatch.Views;
        var depthStart = VrCamera.CockpitPostProcessingPatch.DepthOverrides;
        var merges = VrCamera.CockpitPostProcessingPatch.MergedStacks;
        var cropped = VrCamera.CloudViewportPatch.CroppedViews;
        var empty = VrCamera.EmptyDecalPatch.Empty;
        bool cpuProbe = Environment.GetEnvironmentVariable("NOVR_CPU_THREADS") == "1";
        var fixedStart = Time.fixedTimeAsDouble;
        var fixedStep = Time.fixedDeltaTime;
        var start = Time.realtimeSinceStartupAsDouble;
        int detailStart = StereoDetailFrames;
        int copyStart = VrCamera.ClearAirOcclusionPatch.CopyRequests;
        int checkedStart = VrCamera.ClearAirOcclusionPatch.CheckedViews;
        int skippedStart = VrCamera.ClearAirOcclusionPatch.SkippedViews;
        probe.VerifyBounds = lowInland == "bounds";
        ClearAirOcclusionPatch.ProbeCorners = margins == null ? null : new Vector3[8];
        var previous = start;
        loop?.Boundary();
        var count = 0;
        // Allow the external GPU trace to finish before Unity tears down Vulkan.
        double duration = traceGpu ? 30 : sustained ? 60 : 12;
        while (previous - start < duration && count < intervals.Length)
        {
#if NOVR_PITCH_TRIAL
            canvasProbe?.Select(count);
#endif
            ambientDepth?.Arm(previous-start);
            timers?.SelectWindow(previous-start);
            submission?.Select(count);
            // Switch halfway between timestamped frames to exclude the swap.
            if (count % 20 == 5)
            {
                if (hidden != null) hidden.Enabled = count % 40 == 5;
                if (coverageTrial) ModConfiguration.Instance.CockpitCoverage.Value = count % 40 == 5;
                if (forwardTrial && !CheckMaterial(count % 40 == 5,true))
                    throw new InvalidOperationException("Forward switch failed");
                filter?.Select(count % 40 == 5);
                if (normalTrial) normalSetting.Value = count % 40 == 5;
            }
            if (nearTrial && count % 20 == 5)
                cache!.PreviewFarForSurvey(count % 40 == 5);
            if (mixPacking && count % 20 == 5)
                TerrainPackTrial.Select(count % 40 == 5);
            if (horizontal != null)
            {
                CloudReconstruction.SuppressHorizontalTrial = horizontal == "paired" && count / 10 % 4 is 0 or 3;
                if (horizontal == "active" || horizontal == "paired" && count / 10 % 4 is 1 or 2)
                    expectedShared++;
            }
            yield return end;
            var now = Time.realtimeSinceStartupAsDouble;
            loop?.Boundary();
            intervals[count++] = (now - previous) * 1000;
            ambientDepth?.Save(now-start);
            if ((count-1)%10 == 0) filter?.Verify((count-1)/10%4 is 1 or 2);
            if (forwardTrial && (count-1)%10 == 0 &&
                (!cache!.Depth.BothEyes || ClearAirOcclusionPatch.SkippingThisFrame ||
                 !CheckMaterial((count-1)/10%4 is 1 or 2,false)))
                _surveyFailure = "Unexpected terrain forward sequence";
            if (normalTrial && (count-1)%10 == 0 && !cache!.VerifyNormals((count-1)/10%4 is 1 or 2))
                _surveyFailure = "Lost terrain normal sequence";
            if (mixPacking && (count-1)%10 == 0 && !TerrainPackTrial.Valid((count-1)/10%4 is 1 or 2))
                _surveyFailure = "Lost packed terrain sequence";
            if (nearTrial && (count-1)%10 == 0 && !cache!.VerifySurveyMaterials((count-1)/10%4 is 1 or 2))
                _surveyFailure = "Lost near material sequence";
            if (descent != null)
                descent[count-1] = (Time.frameCount,main.transform.GlobalPosition().AsVector3().y,
                    ClearAirOcclusionPatch.Clearance,ClearAirOcclusionPatch.SeaClearance,
                    ClearAirOcclusionPatch.Status,ClearAirOcclusionPatch.SkippingThisFrame);
            if (margins != null && (count-1)%10 == 0 && ClearAirOcclusionPatch.Status == "nearby")
                margins.Add((Time.frameCount, ClearAirOcclusionPatch.ProbeBox(main,75),
                    ClearAirOcclusionPatch.ProbeBox(main,37.5f), ClearAirOcclusionPatch.ProbeBox(main,0),
                    ClearAirOcclusionPatch.ProbeBox(main,75,1 << 6), ClearAirOcclusionPatch.ProbeBox(main,75,~(1 << 6)),
                    ClearAirOcclusionPatch.ProbeCornerPadding(main)));
            if (routeSamples != null)
                routeSamples[count-1] = (Time.frameCount, main.transform.GlobalPosition().AsVector3(), probe.Forward);
            profile.Record(intervals[count - 1]);
            if (tracking) TerrainLodTrial.Observe(probe.LeftVP,probe.RightVP);
            worldCosts?.Advance(probe.Forward);
            if (shading) materials!.Advance();
            if (bake != null && count % 10 == 0) bake.UpdateDistance(main.transform.position, useBake);
            details?.Record(probe);
            previous = now;
            var yaw = Mathf.DeltaAngle(initialYaw, Mathf.Atan2(probe.Forward.x, probe.Forward.z) * Mathf.Rad2Deg);
            minYaw = Mathf.Min(minYaw, yaw);
            maxYaw = Mathf.Max(maxYaw, yaw);
            if (lookingDown)
            {
                var elevation = Mathf.Asin(Mathf.Clamp(probe.Forward.y, -1, 1)) * Mathf.Rad2Deg;
                minElevation = Mathf.Min(minElevation, elevation);
                maxElevation = Mathf.Max(maxElevation, elevation);
            }
            var cameras = SceneSingleton<CameraStateManager>.i;
            if (solar != null && solar.SolarSet?.Valid(solarMode == "active") != true)
                { Finish(false,"Solar partition lost"); yield break; }
            if (!probe.Matches(width, height, xr, stereo != null) || stereo?.Complete == false ||
                runtimeTiles && (!terrain || !terrain!.Ready || terrain.Scenery.Ready != scenery) || liveTiles?.Valid(split) == false || aircraft == null || aircraft.disabled || aircraft.gearDeployed != ground ||
                cameras == null || cameras.currentState != cameras.cockpitState)
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, $"Benchmark lost the cockpit, view pair or render size. {stereo}");
                yield break;
            }
            if (cloudMask != null && !cloudMask.Valid(maskMode == "active"))
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, "Cloud mask did not match the requested mode in both eyes");
                yield break;
            }
            if (hidden != null && (!hidden.Valid || hidden.Enabled != ((count-1+15)%40 >= 20) ||
                ClearAirOcclusionPatch.SkippingThisFrame))
                _surveyFailure = $"Hidden coverage failed at {count}";
            if (coverageTrial)
            {
                bool expected = (count-1+15)%40 >= 20;
                if (expected) trialViews += 2;
                if (CockpitCoveragePass.Instance.Valid != expected || CockpitCoveragePass.Instance.Views != trialViews ||
                    ClearAirOcclusionPatch.SkippingThisFrame)
                    _surveyFailure = $"Unexpected cockpit coverage or depth mode at {count}";
            }
            if (coverage?.Valid == false)
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, $"Missing stereo cockpit coverage ({coverage.Status})");
                yield break;
            }
            if (order != null && !order.Valid(true))
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, "Tree order changed during measurement");
                yield break;
            }
            if (expectMono)
                midpointError = Mathf.Max(midpointError, Vector3.Distance(MonoCloudTrial.LastOrigin, (probe.LeftEye + probe.RightEye) * .5f));
            bool stockCloudPair = runtimeClouds && CloudResolutionTrial.StockPair;
            if (stockCloudPair) stockCloudPairs++;
            if (cloudMode != null && (CloudReconstruction.Runtime != runtimeClouds ||
                CloudReconstruction.Enabled != runtimeClouds || CloudReconstruction.RenderedPair != (runtimeClouds && !stockCloudPair)))
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, $"Unexpected cloud state {cloudMode} starts={CloudController.Starts} {CloudReconstruction.Failure}");
                yield break;
            }
            if (rebuild != null && !rebuild.Matches(reconstruct))
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, "Unexpected cloud reconstruction view count");
                yield break;
            }
            if (cloudTrial?.Valid == false)
            {
                RenderPipelineManager.beginCameraRendering -= Observe;
                Finish(false, $"Unexpected live cloud inputs: {_cloudViewport}, {_cloudEyes} eyes, {_actualSpacing}m, {cloudTrial.Sun}");
                yield break;
            }
        }
        if (cpuProbe || loop != null)
        {
            var fixedElapsed = Time.fixedTimeAsDouble - fixedStart;
            File.WriteAllText(Path.Combine(_output,"measurement-end.txt"), FormattableString.Invariant(
                $"frames={count} fixedElapsed={fixedElapsed:F6} firstStep={fixedStep:F7} lastStep={Time.fixedDeltaTime:F7} timeScale={Time.timeScale} simulation={Physics.simulationMode} graphics={SystemInfo.renderingThreadingMode}"));
        }
        // Fence the pending stereo graph before serializing the loop trace.
        // Otherwise the last query can include hundreds of ms of CSV output.
        if (timers != null && !timers.Save(_output)) _surveyFailure="Incomplete GPU pass timestamps";
        if (coverageTrial) ModConfiguration.Instance.CockpitCoverage.Value = false;
        CloudReconstruction.SuppressHorizontalTrial = false;
        if (matchRoute) RecordRoute(aircraft, "end");
        submission?.Save(_output,count);
        submission?.Dispose();
        worldCosts?.Dispose();
        loop?.Save(_output);
        canvasProbe?.Save(_output);
        if (routeSamples != null)
        {
            using var routeLog = File.CreateText(Path.Combine(_output,"flight-poses.csv"));
            routeLog.WriteLine("frame,x,y,z,dx,dy,dz");
            for (int i=0; i<count; i++)
            {
                var (frame, p, d) = routeSamples[i];
                routeLog.WriteLine(FormattableString.Invariant($"{frame},{p.x:F3},{p.y:F3},{p.z:F3},{d.x:F5},{d.y:F5},{d.z:F5}"));
            }
        }
        if (xr && Environment.GetEnvironmentVariable("NOVR_SURFACE_SURVEY") == "1")
            SurfaceSurvey.Save(_output, main, probe.LeftVP, probe.RightVP);
        var summary = profile.Report() + $", hour {level.timeOfDay:F2}, daylight {level.isDayLight}, conditions {level.conditions:F2}";
        if (xr) summary += $", view yaw span {maxYaw - minYaw:F1} deg";
        if (lookingDown)
        {
            summary += $", elevation {minElevation:F1} to {maxElevation:F1} deg";
            if (!(moving && minElevation < -50 && maxElevation < -20 && maxElevation - minElevation > 16))
                _surveyFailure = $"Downward sweep missing from XR views. {summary}";
        }
        if (lodFlight)
        {
            if (!(tracking ? TerrainLodTrial.CheckTracking(main) : TerrainLodTrial.Check(main,lodMode=="active"))) _surveyFailure = "LOD end";
            if (tracking)
            {
                if (!TerrainLodTrial.StopTracking(cache!,Vector3.Distance(lodStart,main.transform.GlobalPosition().AsVector3()),_output)) _surveyFailure = "No terrain LOD transitions on route";
            }
            else TerrainLodTrial.Apply(false);
            if (!TerrainLodTrial.Check(main,false,restored:true)) _surveyFailure = "LOD restoration";
            TerrainLodTrial.Clear();
            summary += $", distant LOD {lodMode} restored";
        }
        if (hidden != null) summary += ", paired hidden coverage verified";
        if (runtimeTiles) summary += ", gameplay terrain active";
        if (solar != null) summary += $", solar {solarMode} tiles={solar.SolarSet!.Meshes.Count}";
        if (shading) materials!.Apply(false);
        if (cache != null)
        {
            if (normalTrial) normalSetting.Value = false;
            if (normalEnabled)
            {
                if (!cache.VerifyNormals(true)) _surveyFailure = "Missing terrain normals";
                summary += ", simplified terrain normals";
            }
            if (filter != null)
            {
                filter.Select(false);
                summary += $", restored terrain filter {filterMode} textures={filter.Count}";
            }
            if (forwardTrial)
            {
                if (!CheckMaterial(false,true)) _surveyFailure = "Terrain forward restoration failed";
                summary += rangeTrial ? ", terrain range trial verified" : bumpTrial ? ", terrain bump trial verified" : ", terrain forward trial verified, incomplete imagery";
            }
            if (nearTrial)
            {
                cache.PreviewFarForSurvey(false);
                summary += ", near material trial verified, incomplete imagery";
            }
            int primes = TerrainDepth.Views - terrainDepthStart;
            if (primes != (ModConfiguration.Instance.PrimeTerrain.Value ? 2*count : 0))
                _surveyFailure = $"Unexpected terrain depth views {primes}/{count*2}";
            summary += $", terrain depth views={primes}";
            if (primes > 0)
            {
                int candidates = TerrainDepth.Candidates - depthCandidates;
                int submitted = TerrainDepth.Submitted - depthSubmitted;
                summary += $", terrain depth draws={submitted}/{candidates}";
                if (submitted <= 0 || submitted > candidates || (TerrainDepth.SkipCullingForTest && submitted != candidates))
                    _surveyFailure = $"Invalid terrain depth submissions {submitted}/{candidates}";
            }
            summary += $", cached terrain {cacheMode} far={cache.FarCount} switches={cache.Switches}";
            if (terrain!.Cache != cache || !cache.Ready || (cache.FarCount > 0) != (cacheMode == "active"))
                _surveyFailure = "Lost live terrain cache";
            if (liveLod != null)
            {
                summary += $", terrain LOD {liveLod} reduced={cache.ReducedTiles} switches={cache.LodSwitches} minimum={TerrainLod.Minimum} error={TerrainLod.ErrorLimit}";
                if (!cache.VerifyLods(main, expectLod, expectLod)) _surveyFailure = "Terrain LOD end failed";
            }
            // Keep all subsystem counters on the same final measured frame.
            if (terrain.Cache == cache) cache.Tick(null,false);
            if (liveLod != null && !cache.VerifyLods(main, expectLod, false))
                _surveyFailure = "Terrain LOD restoration failed";
            if (normalTrial || normalEnabled)
            {
                if (!cache.VerifyNormals(false) || cache.FarCount != 0) _surveyFailure = "Normal restoration failed";
                summary += ", restored terrain normals";
            }
            ModConfiguration.Instance.CacheTerrain.Value = false;
            terrain.PreviewOriginal = false;
        }
        if (bake != null)
        {
            if (!bake.Valid(useBake)) _surveyFailure = "Lost terrain bake";
            summary += $", terrain bake {bakeMode} switches={bake.Switches}";
            bake.Apply(false);
        }
        if (queueTest != null)
        {
            if (!CheckTileQueues(privateOrder)) _surveyFailure = "Terrain order changed during timing";
            summary += $", runtime terrain queue {(privateOrder ? 2499 : 2000)}";
        }
        if (terrainOrder != null)
        {
            if (!materials!.Valid(lateOrder)) _surveyFailure = "Lost terrain material after timing";
            summary += $", terrain order {terrainOrder}";
            materials.Apply(false);
        }
        if (shading) summary = "Terrain shader cost probe, incomplete imagery, exclude FPS. " + summary;
        if (cloudTrial != null) summary += $", both cloud views {cloudTrial.Size}x{cloudTrial.Size} spacing {cloudTrial.Spacing}m, {cloudTrial.Sun}";
        if (ground) summary += ", ground fixture";
        if (clearAir)
        {
            int checks = VrCamera.ClearAirOcclusionPatch.CheckedViews - checkedStart;
            int skips = VrCamera.ClearAirOcclusionPatch.SkippedViews - skippedStart;
            if (probe.VerifyBounds)
            {
                summary += $", verified bounds {probe.BoundedViews}/{skips}";
                if (probe.BoundedViews != skips) _surveyFailure = $"XR view outside clearance. {summary}";
                probe.VerifyBounds = false;
                ClearAirOcclusionPatch.ProbeCorners = null;
            }
            summary += $", clear air {skips}/{checks} ({VrCamera.ClearAirOcclusionPatch.Status}, radius {VrCamera.ClearAirOcclusionPatch.Clearance:F1}m)";
            int copies = VrCamera.ClearAirOcclusionPatch.CopyRequests - copyStart;
            if (copyWorld) summary += $", world copy requests {copies}";
            if (copies != (copyWorld && (!occlude || noPanel) && !liveCoverage ? skips : 0)) _surveyFailure = "Unexpected world copy request count";
            int expectedSkips = ground ? 0 : checks;
            if (descent != null)
            {
                expectedSkips = 0;
                using var log = File.CreateText(Path.Combine(_output,lowInland == null ? "sea.csv" : "inland.csv"));
                log.WriteLine("frame,height,radial,vertical,status,skip");
                for (int i=0; i<count; i++)
                {
                    var d = descent[i];
                    if (d.skip) expectedSkips += 2;
                    log.WriteLine(FormattableString.Invariant($"{d.frame},{d.height:F3},{d.radial:F3},{d.vertical:F3},{d.status},{(d.skip ? 1 : 0)}"));
                }
                var route = lowInland == null ? $"sea {seaMode}" : $"inland {lowInland}";
                if (margins != null)
                {
                    using var boxes = File.CreateText(Path.Combine(_output,"ao-margins.csv"));
                    boxes.WriteLine("frame,full,half,zero,layer6,other,corners");
                    foreach (var m in margins)
                        boxes.WriteLine($"{m.frame},{m.full},{m.half},{m.zero},{m.surface},{m.other},{m.corners}");
                }
                summary += $", {route} {descent[0].height:F0} to {descent[count-1].height:F0} m";
            }
            if (checks != count*2 || skips != expectedSkips)
                _surveyFailure = $"Unexpected AO state: {summary}";
        }
        if (stereoDetail)
        {
            summary += $", stereo detail frames {StereoDetailFrames - detailStart}";
            if (StereoDetailFrames - detailStart != count) _surveyFailure = "Missing stereo detail inputs";
        }
        if (liveTiles != null) summary += $", terrain {tileMode}";
        if (moving && maxYaw - minYaw < 50) _surveyFailure = "Requested motion missing from XR views.";
        if (night && level.isDayLight) _surveyFailure = "Night lighting did not activate.";
        if (xr)
            summary += $", merged stacks {VrCamera.CockpitPostProcessingPatch.MergedStacks - merges}, " +
                       $"empty decal views {VrCamera.EmptyDecalPatch.Empty - empty}, cropped cloud views {VrCamera.CloudViewportPatch.CroppedViews - cropped}, shared HUD views {VrUi.HudLayerRendering.SplitCullHits - shared}";
        int masks = VrCamera.CockpitOcclusionPatch.Views - maskedStart;
        if (xr) summary += $", masked views {masks}";
        if (vortexBypass)
        {
            int views = CockpitCoveragePass.Instance.Views - coverageStart;
            summary += $", Vortex coverage bypass views {views}";
            if (views != 0 || CockpitCoveragePass.Enabled || !ModConfiguration.Instance.CockpitCoverage.Value)
                _surveyFailure = "Vortex coverage bypass did not hold";
        }
        if (coverage != null)
        {
            int covered = coverage.Views - coverageStart;
            summary += $", cockpit coverage views {covered}";
            if (covered != 2*count) _surveyFailure = "Unexpected live coverage count";
        }
        if (noPanel && VrCamera.CockpitOcclusionPatch.Status != "no panel")
            _surveyFailure = $"Expected missing panel, got {VrCamera.CockpitOcclusionPatch.Status}";
        if (masks != (occlude && !noPanel ? 2*count : 0))
            _surveyFailure = $"Unexpected masked views {masks}/{2*count} ({VrCamera.CockpitOcclusionPatch.Status})";
        var overrides = VrCamera.CockpitPostProcessingPatch.DepthOverrides - depthStart;
        if (xr) summary += $", cockpit depth overrides {overrides}";
        if (overrides != (skipDepth ? count : 0)) _surveyFailure = "Unexpected cockpit depth override count.";
        if (rebuild != null)
        {
            rebuild.Apply(false);
            if (!rebuild.Check(reconstruct || CloudReconstruction.CompareSharing)) _surveyFailure = "Moving cloud dispatch mismatch";
            summary += $", cloud reconstruction {liveMode}";
        }
        if (monoTrial)
        {
            int pairs = MonoCloudTrial.Pairs - monoStart;
            summary += $", mono pairs {pairs}/{count}, max midpoint error {midpointError:F6} m";
            if (pairs != (expectMono ? count : 0) || !(midpointError <= .002f))
                _surveyFailure = $"Unexpected midpoint pair count or origin. {summary}";
        }
        if (cloudMode != null)
        {
            int sharedViews = CloudReconstruction.SharedViews - initialShared;
            int commands = CloudReconstruction.Commands - initialCommands;
            bool wide = Environment.GetEnvironmentVariable("NOVR_SIMULATED_WIDE_RIGHT") == "1";
            if (runtimeClouds)
            {
                if (Environment.GetEnvironmentVariable("NOVR_TEST_SINGLE_SKY") is "0" or "1" &&
                    CloudReconstruction.SingleSky != (Environment.GetEnvironmentVariable("NOVR_TEST_SINGLE_SKY") == "1"))
                    _surveyFailure = "Unexpected full-grid cloud storage path";
                summary += $", single sky={CloudReconstruction.SingleSky}";
                if (Environment.GetEnvironmentVariable("NOVR_TEST_DEPTH_STORAGE") == "1")
                {
                    summary += $", verified depth resources={CloudReconstruction.StorageCount}";
                    if (!CloudReconstruction.VerifyStorage || CloudReconstruction.StorageCount == 0)
                        _surveyFailure = "Direct depth trial did not bind native views";
                }
                int reconstructed = count - stockCloudPairs;
                summary += $", stock cloud pairs={stockCloudPairs}/{count}";
                double opacity = -1;
                bool valid = CloudResolutionTrial.StockPair ? CloudReconstruction.StockDispatchesValid :
                    CloudReconstruction.VerifyDispatches(out opacity);
                if (lookingDown && opacity >= 0) summary += $", final cloud opacity {opacity:F5}";
                if (!valid || sharedViews != (wide ? expectedShared : reconstructed) ||
                    commands != (CloudReconstruction.AlignedDepth ? 4*reconstructed : 2*reconstructed+sharedViews))
                    _surveyFailure = $"Runtime cloud dispatch mismatch shared={sharedViews}, commands={commands}, pairs={count}, opacity={opacity:F5}. {summary}";
            }
            summary += $", runtime clouds {cloudMode} starts={CloudController.Starts} stops={CloudController.Stops} shared={sharedViews} commands={commands} aligned={CloudReconstruction.AlignedDepth} fullGrid={CloudReconstruction.FullGrid}";
        }
        if (cloudMask != null) summary += $", cloud coverage {maskMode}";
        var surveyName = Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY");
        if (xr && _surveyFailure == null && surveyName == "stereopreview")
            yield return CompareStereoPreview(main,probe,width,height);
        if (xr && _surveyFailure == null && surveyName == "xrmesh")
            yield return InspectXrMeshes(main,probe,width,height);
        if (_surveyFailure == null && cacheMode == "active" && Environment.GetEnvironmentVariable("NOVR_CACHE_RECOVERY") == "1")
            yield return CacheRecovery(terrain!,end);
        if (packTrial)
        {
            if (!moving && _surveyFailure == null)
                yield return CompareViews(probe,width,height,"terrainpack",TerrainPackTrial.Select,TerrainPackTrial.Valid);
            TerrainPackTrial.Clear();
            summary += $", verified 558 terrain buffer pairs, mixed={mixPacking}";
        }
        if (xr && _surveyFailure == null && surveyName == "solartiles")
        {
            var tiles = solar!.SolarSet!;
            var panels = tiles.Renderers();
            var largest = panels[0];
            foreach (var r in panels)
                if (r.GetComponent<MeshFilter>().sharedMesh.vertexCount > largest.GetComponent<MeshFilter>().sharedMesh.vertexCount)
                    largest = r;
            var root = main.transform.parent;
            var origin = root.position;
            var rotation = root.rotation;
            var view = largest.bounds.center + new Vector3(0,600,-650);
            var aim = Quaternion.LookRotation(largest.bounds.center-view);
            void Hold() => root.SetPositionAndRotation(view,aim);
            float scale = Time.timeScale;
            Time.timeScale = 0;
            Application.onBeforeRender += Hold;
            void Select(bool active)
            {
                solar.PreviewOriginal = !active;
                tiles.Apply(active);
            }
            try
            {
                yield return CompareViews(probe,width,height,"solartiles",Select,
                    active => solar.SolarSet == tiles && tiles.Valid(active));
                Select(true);
                foreach (var r in panels) r.forceRenderingOff = true;
                for (int i=0;i<10;i++) yield return end;
                var display = VrUi.HudLayerRendering.GetRunningDisplay();
                for (int eye=0;eye<2;eye++) SaveEye(display!,eye,"hidden");
            }
            finally
            {
                Application.onBeforeRender -= Hold;
                root.SetPositionAndRotation(origin,rotation);
                Time.timeScale = scale;
                foreach (var r in panels) r.forceRenderingOff = false;
                Select(true);
            }
        }
        if (xr && _surveyFailure == null && surveyName is "terraincache" or "terraindepth" or "terrainnormals")
        {
            if (!InlandBenchmark || !privateOrder || !runtimeTiles || cacheMode != null)
                throw new InvalidOperationException("Unexpected cache comparison");
            float prior = Time.timeScale;
            try
            {
                Time.timeScale = 0;
                terrain!.PreviewOriginal = surveyName == "terraincache";
                yield return PrepareCache(terrain,end);
                if (_surveyFailure == null)
                {
                    var built = terrain.Cache!;
                    if (surveyName == "terrainnormals")
                    {
                        if (moving || !clearAir || lowInland != "bounds") throw new InvalidOperationException("Expected fixed close terrain");
                        yield return CompareNormalViews(main,probe,width,height,built);
                    }
                    else if (surveyName == "terraindepth")
                    {
                        yield return CompareViews(probe,width,height,surveyName,
                            active => ModConfiguration.Instance.PrimeTerrain.Value = active,
                            active => terrain.Cache == built && built.FarCount is > 0 and < 558 &&
                                (active ? built.Depth.BothEyes && built.Depth.Count == 558-built.FarCount : TerrainDepth.Active == null));
                    }
                    else yield return CompareViews(probe,width,height,surveyName,
                        active => terrain.PreviewOriginal = !active,
                        active => terrain.Cache == built && (active ? built.FarCount is > 0 and < 558 : built.FarCount == 0));
                    if (_surveyFailure == null && Environment.GetEnvironmentVariable("NOVR_TERRAIN_CROSSING") is "1" or "outbound")
                    {
                        terrain.PreviewOriginal = false;
                        yield return end;
                        yield return CaptureTerrainCrossing(terrain,main,end);
                    }
                }
            }
            finally
            {
                terrain!.PreviewOriginal = false;
                ModConfiguration.Instance.CacheTerrain.Value = false;
                Time.timeScale = prior;
            }
            yield return end;
            if (terrain.Cache != null || !CheckTileQueues(true)) _surveyFailure = "Terrain cache rollback failed";
        }
        if (xr && _surveyFailure == null && surveyName is "scenerycost" or "scenerytiles")
            yield return SceneryCosts(probe,width,height,surveyName == "scenerytiles");
        if (xr && _surveyFailure == null && surveyName == "terrainvisibility")
            yield return CaptureOcclusion(main, probe, width, height);
        if (xr && _surveyFailure == null && surveyName is "cloudorigins" or "terrainorigins")
            yield return CompareCloudOrigins(probe, width, height, occlude, surveyName == "terrainorigins", terrain);
        if (xr && _surveyFailure == null && surveyName == "cloudquality")
        {
            var controller = FindFirstObjectByType<CloudController>();
            if (!runtimeClouds || !controller || !CloudReconstruction.Enabled)
                throw new InvalidOperationException("Expected active cloud renderer");
            try
            {
                yield return CompareViews(probe,width,height,surveyName,controller.SelectForComparison,
                    active => CloudReconstruction.Enabled == active && CloudReconstruction.RenderedPair == active &&
                        CloudReconstruction.Failure == null);
            }
            finally { controller.SelectForComparison(true); }
        }
        if (xr && _surveyFailure == null && surveyName == "cloudmask")
        {
            using var trial = new CloudMaskTrial();
            yield return CompareViews(probe, width, height, surveyName, trial.Apply, trial.Valid);
        }
        if (xr && _surveyFailure == null && surveyName == "cockpitalpha")
        {
            using var trial = new CockpitAlphaTrial();
            yield return CompareViews(probe, width, height, surveyName, trial.Apply,
                enabled => probe.Descriptor.graphicsFormat == (enabled
                    ? UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat
                    : UnityEngine.Experimental.Rendering.GraphicsFormat.B10G11R11_UFloatPack32), trial);
        }
        if (xr && _surveyFailure == null && surveyName == "cloudrebuild")
        {
            using var trial = new CloudReconstruction(_output, descriptor);
            yield return CompareViews(probe, width, height, surveyName, trial.Select, trial.Matches);
            if (!trial.Check()) _surveyFailure = "Cloud reconstruction dispatch mismatch";
        }
        if (xr && _surveyFailure == null && surveyName is "terrainorder" or "terrainfilter" or "terrainfar")
        {
            using var trial = new TerrainShadingProbe(_output, surveyName == "terrainfilter", ExpectedTiles, privateOrder,
                farView: surveyName == "terrainfar" ? main : null);
            yield return CompareViews(probe,width,height,surveyName,trial.Apply,trial.Valid);
        }
        if (xr && _surveyFailure == null && surveyName == "treeorder")
        {
            using var trial = new TreeOrderTrial(_output);
            yield return CompareViews(probe,width,height,surveyName,trial.Apply,trial.Valid);
        }
        if (xr && _surveyFailure == null && surveyName == "treedepth")
        {
            using var trial = new TreeDepthTrial(_output);
            yield return CompareViews(probe,width,height,surveyName,trial.Apply,trial.Valid);
        }
        if (xr && _surveyFailure == null && surveyName == "treelod")
        {
            float previousScale = Time.timeScale;
            Time.timeScale = 0;
            try
            {
                for (int i=0;i<6;i++) yield return end;
                using var trial = new TreeLodTrial(_output,main);
                yield return CompareViews(probe,width,height,surveyName,trial.Apply,trial.Valid);
            }
            finally { Time.timeScale=previousScale; }
        }
        if (xr && _surveyFailure == null && surveyName == "treecasters")
        {
            float previousScale = Time.timeScale;
            Time.timeScale = 0;
            try
            {
                using var splits = new ShadowSurvey(main);
                for (int i=0;i<6;i++) yield return end;
                using var trial = new TreeCasterTrial(_output,splits);
                yield return CompareViews(probe,width,height,surveyName,trial.Apply,trial.Valid);
            }
            finally { Time.timeScale=previousScale; }
        }
        if (xr && _surveyFailure == null && surveyName == "treesplits")
        {
            using var splits = new ShadowSurvey(main);
            for (int i=0;i<4;i++) yield return end;
            splits.TreeCoverage(_output,probe.LeftEye);
        }
        if (xr && _surveyFailure == null && surveyName == "treecard")
        {
            using var trial = new TreeCardTrial(_output);
            yield return CompareViews(probe,width,height,surveyName,trial.Apply,trial.Valid);
        }
        if (xr && _surveyFailure == null && surveyName is "worldpair" or "treepair")
            yield return CaptureWorldPair(probe,width,height);
        if (xr && _surveyFailure == null && surveyName == "cloudhistory")
        {
            var priorConditions = level.conditions;
            try
            {
                if (Environment.GetEnvironmentVariable("NOVR_HISTORY_OVERCAST") == "1")
                {
                    level.conditions = .72f;
                    yield return new WaitForSecondsRealtime(2);
                }
                File.WriteAllText(Path.Combine(_output,"history-weather.txt"), $"conditions={level.conditions:F5}");
                yield return CaptureCloudHistory(probe, width, height);
            }
            finally { level.conditions = priorConditions; }
        }
        if (xr && _surveyFailure == null && surveyName == "cloudcapture")
            yield return CaptureCloudViews(main, probe, width, height);
        if (xr && surveyName == "occluders") CockpitOcclusionTrial.Inspect(_output, aircraft);
        if (xr && _surveyFailure == null && surveyName == "occluders")
        {
            using var trial = new CockpitOcclusionTrial(_output);
            yield return CompareViews(probe, width, height, surveyName, trial.Apply, trial.Valid);
        }
        if (xr && _surveyFailure == null && surveyName == "cockpitdepth")
            yield return CockpitDepthTrial(main, probe, width, height);
        if (xr && _surveyFailure == null && surveyName is "cloudscale" or "cloudsteps" or "cloudspacing" or "cloudstride")
            yield return CloudTrial(probe, width, height, surveyName);
        bool inlandSurvey = lowInland == "bounds" && surveyName == "clearair";
        if (clearAir && lowInland == null && _surveyFailure == null && (seaMode == null || seaMode == "vertical" && surveyName == "clearair"))
            yield return CheckClearAir(main, ground);
        if (xr && _surveyFailure == null && surveyName == "worldcopy")
        {
            if (!clearAir || ground || occlude || liveCoverage)
                throw new InvalidOperationException("World copy survey requires clear air without cockpit masking");
            try
            {
                yield return CompareViews(probe,width,height,surveyName,
                    enabled => ModConfiguration.Instance.CopyWorldDepth.Value = enabled,
                    enabled => ModConfiguration.Instance.CopyWorldDepth.Value == enabled &&
                        VrCamera.ClearAirOcclusionPatch.SkippingThisFrame);
            }
            finally { ModConfiguration.Instance.CopyWorldDepth.Value = copyWorld; }
        }
        if (inlandSurvey && _surveyFailure == null)
        {
            // Freeze before the proximity test as well. Its hold check takes
            // nearly a second of real time, enough to fly into a different cell.
            var priorScale = Time.timeScale;
            Time.timeScale = 0;
            try
            {
                yield return CheckClearAir(main, false);
                if (_surveyFailure == null)
                    yield return CompareViews(probe, width, height, "clearair",
                        enabled => ClearAirOcclusionPatch.ForceSphereForTest = !enabled,
                        enabled => ClearAirOcclusionPatch.SkippingThisFrame == enabled &&
                            ClearAirOcclusionPatch.Status == (enabled ? "clear" : "nearby"));
                if (_surveyFailure != null)
                    _surveyFailure += $" sphere={ClearAirOcclusionPatch.ForceSphereForTest} status={ClearAirOcclusionPatch.Status} skip={ClearAirOcclusionPatch.SkippingThisFrame}";
            }
            finally
            {
                ClearAirOcclusionPatch.ForceSphereForTest = false;
                Time.timeScale = priorScale;
            }
        }
        else if (xr && _surveyFailure == null && surveyName == "clearair" && seaMode == "vertical")
        {
            try
            {
                yield return CompareViews(probe, width, height, "clearair",
                    enabled => ClearAirOcclusionPatch.ForceRadialSeaForTest = !enabled,
                    enabled => ClearAirOcclusionPatch.SkippingThisFrame == enabled &&
                        ClearAirOcclusionPatch.Status == (enabled ? "clear" : "sea level"));
            }
            finally { ClearAirOcclusionPatch.ForceRadialSeaForTest = false; }
        }
        else if (xr && _surveyFailure == null && surveyName == "clearair")
        {
            var setting = ModConfiguration.Instance.ClearAirOcclusion;
            var original = setting.Value;
            try
            {
                yield return CompareViews(probe, width, height, "clearair", value => setting.Value = value,
                    enabled => setting.Value == enabled && (!enabled ||
                        VrCamera.ClearAirOcclusionPatch.SkippingThisFrame == !ground));
            }
            finally { setting.Value = original; }
        }
        shadows?.Save(_output);
        details?.Save(_output);
        if (xr && Environment.GetEnvironmentVariable("NOVR_AMBIENT_COSTS") == "1")
            yield return AmbientCosts(main, probe, width, height);
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") is "ambient" or "reconstruct")
            yield return AmbientImages(main, probe, width, height);
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "depthformat")
            yield return DepthFormatTrial(main, probe, width, height);
        if (xr && Environment.GetEnvironmentVariable("NOVR_TREE_COSTS") is "1" or "shadows")
        {
            var scale = Time.timeScale;
            Time.timeScale = 0;
            try { yield return TreeCosts(probe, width, height); }
            finally { Time.timeScale = scale; }
        }
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "clusters")
            ClusterSurvey.Save(_output, main, probe.LeftVP, probe.RightVP, width, height);
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "support")
            CloudSupportSurvey.Save(_output, main, probe.LeftVP, probe.RightVP, probe.LeftEye, probe.RightEye, width, height);
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") is "tiles" or "tileviews")
        {
            using var trial = new TerrainTileTrial();
            // Keep setup duration from changing the fixture or floating origin.
            var scale = Time.timeScale;
            Time.timeScale = 0;
            try
            {
                yield return trial.Build(_output, probe.LeftVP, probe.RightVP);
                if (Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "tileviews")
                    yield return TerrainViews(main, probe, width, height, trial);
                else
                    yield return CompareViews(probe, width, height, "tiles", trial.Apply, trial.Valid);
            }
            finally { Time.timeScale = scale; }
        }
        if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "allocation")
        {
            yield return CompareCloudViewport(probe, width, height);
        }
        else if (xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "hudcull")
        {
            var last = VrUi.HudLayerRendering.SplitCullHits;
            bool Valid(bool enabled)
            {
                int delta = VrUi.HudLayerRendering.SplitCullHits - last;
                last += delta;
                return enabled ? delta >= 2 : delta == 0;
            }
            try
            {
                yield return CompareViews(probe, width, height, "hudcull", enabled =>
                {
                    VrUi.HudLayerRendering.ShareSplitCull = enabled;
                    last = VrUi.HudLayerRendering.SplitCullHits;
                }, Valid);
            }
            finally { VrUi.HudLayerRendering.ShareSplitCull = true; }
        }
        else if (xr && Environment.GetEnvironmentVariable("NOVR_COLOR_TRIAL") == "ao")
            yield return AmbientBlur(main, probe, width, height);
        else if (xr && Environment.GetEnvironmentVariable("NOVR_COLOR_TRIAL") == "cockpit")
            yield return CockpitColorTrial(main, probe, width, height);
        else if (xr && Environment.GetEnvironmentVariable("NOVR_COLOR_TRIAL") == "1")
            yield return ColorTrial(main, probe, width, height);
        else if (xr && Environment.GetEnvironmentVariable("NOVR_DECAL_TRIAL") == "1")
            yield return DecalTrial(main, probe, width, height);
        else if (xr && Environment.GetEnvironmentVariable("NOVR_POST_TRIAL") == "1")
            yield return PostTrial(main, probe, width, height);
        else if (xr && Environment.GetEnvironmentVariable("NOVR_STACK_TRIAL") == "1")
            yield return StackTrial(probe, width, height);
        if (xr && Environment.GetEnvironmentVariable("NOVR_DEPTH_TRIAL") == "1")
            yield return DepthTrial(main, probe, width, height);
        if (_surveyFailure == null && xr && surveyName is "breakdown" or "optimizedbreakdown")
        {
            var scale = Time.timeScale;
            Time.timeScale = 0;
            try
            {
                using var optimized = surveyName == "optimizedbreakdown" ? new CloudReconstruction(_output, descriptor) : null;
                optimized?.Select(true);
                _profileClouds = optimized;
                foreach (var stage in new[] { "raster", "clouds", "post" })
                {
                    yield return SurveyRenderCosts(main, probe, width, height, stage);
                    if (_surveyFailure != null) break;
                }
                if (optimized != null && !optimized.Check()) _surveyFailure = "Cloud survey dispatch mismatch";
            }
            finally { _profileClouds = null; Time.timeScale = scale; }
        }
        else if (_surveyFailure == null && xr && surveyName is "1" or "empty" or "clouds" or "volume" or "regions" or "cascades" or "post" or "geometry" or "raster")
            yield return SurveyRenderCosts(main, probe, width, height, surveyName);
        if (_surveyFailure == null && xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "caster")
            yield return CasterTest(main);
        if (_surveyFailure == null && xr && Environment.GetEnvironmentVariable("NOVR_PERF_SURVEY") == "nearshadow")
        {
            using var survey = new ShadowSurvey(main);
            yield return CompareViews(probe, width, height, "nearshadow",
                skip => survey.Omit = skip ? 0 : -1, skip => !skip || survey.LastSkipped == Time.frameCount);
            survey.Save(_output);
        }
        if (xr && loop != null && _surveyFailure == null && Environment.GetEnvironmentVariable("NOVR_TEST_CANVAS_POSE") == "1")
            yield return CheckLateCanvasPose(end);
        RenderPipelineManager.beginCameraRendering -= Observe;
        if (runtimeTiles)
        {
            if (solar != null)
            {
                var original = solar.SolarSet!.Original;
                ModConfiguration.Instance.TileSolar.Value = false;
                yield return end;
                yield return end;
                if (solar.Ready || original.forceRenderingOff) _surveyFailure = "Solar restoration failed";
            }
            if (scenery && _surveyFailure == null) yield return CheckSceneryRecovery(terrain!, end);
            ModConfiguration.Instance.TileTerrain.Value = false;
            yield return end;
            yield return end;
            if (!terrain!.Idle || !TerrainRestored() || (scenery && !SceneryMatches(false))) _surveyFailure = "Terrain did not restore after timed flight";
        }
        if (QualitySettings.maxQueuedFrames != initialQueue) QualitySettings.maxQueuedFrames = initialQueue;
        _benchmark = false;
        using (var writer = File.CreateText(Path.Combine(_output, "frames-ms.csv")))
        {
            writer.WriteLine("interval_ms");
            for (var i = 0; i < count; i++)
                writer.WriteLine(intervals[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }
        if (_surveyFailure != null)
        {
            Finish(false, _surveyFailure);
            yield break;
        }
        Finish(count >= 100 && previous - start >= duration - .01,
            $"{(xr ? "NOVR simulated OpenXR" : stereo == null ? "Stock mono" : "Stock synthetic pair")} {aircraft.name}, {target}, {SystemInfo.graphicsDeviceType}, {SystemInfo.graphicsDeviceName}, " +
            $"{SystemInfo.processorType}, quality {QualitySettings.GetQualityLevel()}, " +
            $"{previous - start:F2}s, {summary}" + (scenery ? ", scenery tiles active and restored" : ""));
    }
}
