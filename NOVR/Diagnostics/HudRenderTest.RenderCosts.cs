using NOVR.VrCamera;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;
using NuclearOption.Effects.VolumetricClouds;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private static int _cloudFrame, _cloudEyes;
    private static Vector2Int _cloudViewport;

    private static int _strideLimit, _stepLimit, _actualSteps, _actualStride;
    private static float _actualSpacing, _stepSpacing;
    private static float _maxSunPath, _lightDistance;
    private static int _sunMode = -1, _sunOriginal, _sunActual;

    // The game's PrepareRaymarchProperties resets all three values per view.
    // The separate extinction volume has already been dispatched at stock quality.
    private static void CheckCloudViewport(Vector2Int __0, MaterialPropertyBlock ___raymarchProperties)
    {
        var properties = ___raymarchProperties;
        int steps = properties.GetInt("_VC_MaxRaymarchSteps");
        int stride = properties.GetInt("_VC_MaxRaymarchStride");
        float spacing = properties.GetFloat("_VC_RayStep");
        if (steps == 1024 && stride == 8 && spacing == 30)
        {
            if (_strideLimit > 0)
            {
                properties.SetInt("_VC_MaxRaymarchStride", _strideLimit);
                stride = properties.GetInt("_VC_MaxRaymarchStride");
            }
            if (_stepLimit > 0) properties.SetInt("_VC_MaxRaymarchSteps", _stepLimit);
            // Keep the simultaneous full-grid reference at the stock interval.
            if (_stepSpacing > 0 && (!CloudReconstruction.Runtime || __0 == new Vector2Int(380,380)))
                properties.SetFloat("_VC_RayStep", _stepSpacing);
            spacing = properties.GetFloat("_VC_RayStep");
            steps = properties.GetInt("_VC_MaxRaymarchSteps");
        }
        // The optional second density lookup toward the sun is inside
        // the ray loop. Keep it untouched on the full-rate comparison.
        int sun = properties.GetInt("_VC_FarSunOcclusion");
        if (_sunMode >= 0 && __0 == new Vector2Int(380,380))
        {
            var layer = properties.GetVector("_VC_SunLayerDistanceParams");
            if (properties.GetFloat("_VC_HasDirectLight") > 0 && layer.x < 0)
                _maxSunPath = Mathf.Max(_maxSunPath, layer.y);
            _lightDistance = properties.GetFloat("_VC_LightDistance");
        }
        if (_sunMode == 0 && CloudReconstruction.Runtime && __0 == new Vector2Int(380,380))
            properties.SetInt("_VC_FarSunOcclusion", 0);
        int actualSun = properties.GetInt("_VC_FarSunOcclusion");
        if (_cloudFrame != Time.frameCount)
        {
            _cloudFrame = Time.frameCount;
            _cloudEyes = 0;
            _cloudViewport = __0;
            _actualSteps = steps;
            _actualStride = stride;
            _actualSpacing = spacing;
            _sunOriginal = sun;
            _sunActual = actualSun;
        }
        if (_cloudViewport != __0 || steps != _actualSteps || stride != _actualStride ||
            spacing != _actualSpacing || sun != _sunOriginal || actualSun != _sunActual) _cloudViewport = default;
        _cloudEyes++;
    }

    private sealed class CloudSpacingRun : IDisposable
    {
        private readonly Harmony _patch = new("novr.diagnostics.cloudspacing.live");
        internal readonly int Spacing;

        internal readonly int Size;
        internal CloudSpacingRun(string spacing, bool packed)
        {
            Size = packed ? 380 : 759;
            _maxSunPath = _lightDistance = 0;
            _sunMode = Environment.GetEnvironmentVariable("NOVR_TEST_FAR_SUN") switch
            {
                null => -1, "stock" when packed => 1, "omit" when packed => 0,
                _ => throw new ArgumentException("Far sun trial needs active cloud reconstruction")
            };
            Spacing = spacing switch { "30" => 30, "40" => 40, _ => throw new ArgumentException(nameof(spacing)) };
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
            _patch.Patch(AccessTools.Method(pass, "PrepareRaymarchProperties"),
                postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(CheckCloudViewport)));
            _stepSpacing = Spacing == 30 ? 0 : Spacing;
        }

        internal bool Valid => _cloudFrame == Time.frameCount && _cloudEyes == 2 &&
            _cloudViewport == new Vector2Int(Size, Size) && _actualSteps == 1024 &&
            _actualSpacing == Spacing && _actualStride == 8 &&
            (_sunMode < 0 || _sunOriginal == 1 && _sunActual == _sunMode);

        internal string Sun => $"far sun {_sunOriginal}->{_sunActual}" +
            (_sunMode < 0 ? "" : $", max upward path {_maxSunPath:F1}m vs {_lightDistance:F1}m");

        public void Dispose()
        {
            _sunMode = -1;
            _stepSpacing = 0;
            _patch.UnpatchSelf();
        }
    }

    private IEnumerator CloudTrial(BenchmarkTargetProbe probe, int width, int height, string trial)
    {
        var patch = new Harmony("novr.diagnostics." + trial);
        bool scaling = trial == "cloudscale";
        bool cap = trial == "cloudsteps";
        bool stride = trial == "cloudstride";
        bool spacing = trial == "cloudspacing";
        const int limit = 384;
        const float interval = 40;
        var measurements = new List<string>(10);
        var path = Path.Combine(_output, "cloud-viewports.txt");
        try
        {
            var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
            if (scaling) CloudResolutionTrial.Install(patch);
            patch.Patch(AccessTools.Method(pass, "PrepareRaymarchProperties"),
                postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(CheckCloudViewport)));
            bool log = true;
            bool Valid(bool compact)
            {
                float scale = scaling && compact ? .20f : .25f;
                var expected = new Vector2Int(Mathf.RoundToInt(width * scale), Mathf.RoundToInt(height * scale));
                if (log)
                {
                    measurements.Add($"compact={compact} expected={expected} actual={_cloudViewport} eyes={_cloudEyes} steps={_actualSteps} stride={_actualStride} spacing={_actualSpacing}");
                    log = false;
                }
                return (scaling ? CloudResolutionTrial.Compact == compact :
                        _actualSteps == (compact && cap ? limit : 1024) && _actualStride == (compact && stride ? 16 : 8) &&
                        _actualSpacing == (compact && spacing ? interval : 30)) &&
                    _cloudFrame == Time.frameCount &&
                    _cloudEyes == 2 && _cloudViewport == expected;
            }
            yield return CompareViews(probe, width, height, trial, value =>
            {
                CloudResolutionTrial.Compact = scaling && value;
                _stepLimit = cap && value ? limit : 0;
                _strideLimit = stride && value ? 16 : 0;
                _stepSpacing = spacing && value ? interval : 0;
                log = true;
            }, Valid);
        }
        finally
        {
            _strideLimit = 0;
            _stepLimit = 0;
            _stepSpacing = 0;
            CloudResolutionTrial.Compact = false;
            patch.UnpatchSelf();
            File.WriteAllLines(path, measurements);
        }
    }

    private static CloudReconstruction? _profileClouds;
    internal static bool OmitRebuild => _profileClouds != null && _omitCloudStages >= 2;
    private static int _omitCloudStages;
    private static int _emptyMarchCalls;
    private static int _emptyMode;

    // Rebound by the stock PrepareRaymarchProperties on every invocation.
    // With the composite suppressed, test the cost of traversing a forced
    // empty profile with the normal step budget, then a single step.
    private static void EmptyMarchProbe(MaterialPropertyBlock ___raymarchProperties)
    {
        if (_emptyMode == 0) return;
        _emptyMarchCalls++;
        ___raymarchProperties.SetTexture("_VC_ProfileLut", Texture2D.blackTexture);
        if (_emptyMode == 2) ___raymarchProperties.SetInt("_VC_MaxRaymarchSteps", 1);
    }

    private static int _composites, _raymarches, _volumes;

    private static bool CompositeProbe() { _composites++; return _omitCloudStages < 1; }
    private static bool RaymarchProbe() { _raymarches++; return _omitCloudStages < 2; }
    private static bool VolumeProbe() { _volumes++; return _omitCloudStages < 3; }

    // Isolate each half of the raymarch with its consumer disabled throughout.
    // Unity scissor coordinates start at the bottom left.
    private static int _cloudHalf;
    private static Vector2Int _cloudSize;
    private static AccessTools.FieldRef<object, TextureHandle> _cloudTarget = null!;

    private static void BeginCloudRegion(object data, RasterGraphContext context)
    {
        _raymarches++;
        RTHandle target = _cloudTarget(data);
        var size = _cloudSize = target.GetScaledSize(target.rtHandleProperties.currentViewportSize);
        if (_cloudHalf == 0) return;
        int mid = size.y / 2;
        context.cmd.EnableScissorRect(_cloudHalf > 0
            ? new Rect(0, mid, size.x, size.y - mid)
            : new Rect(0, 0, size.x, mid));
    }

    private static int _cropped;
    private static bool _paintCloudMargins, _paintControl;

    private IEnumerator CompareCloudViewport(BenchmarkTargetProbe probe, int width, int height)
    {
        var setting = ModConfiguration.Instance.CropCloudViewport;
        var initial = setting.Value;
        VrCamera.CloudViewportPatch.Diagnostic = (context, rect) =>
        {
            _cropped++;
            if (_paintCloudMargins) context.cmd.ClearRenderTarget(false, true, new Color(8, 0, 8, 1));
            return _paintControl ? new Rect(0, 0, 1, 1) : rect;
        };
        try
        {
            bool Valid(bool crop)
            {
                int n = _cropped;
                _cropped = 0;
                if (crop && (n < 2 || n % 2 != 0))
                    File.WriteAllText(Path.Combine(_output, "crop-failure.txt"), $"cropped={n} scale={ScalableBufferManager.widthScaleFactor}x{ScalableBufferManager.heightScaleFactor}");
                return crop ? n >= 2 && n % 2 == 0 : n == 0;
            }
            yield return CompareViews(probe, width, height, "allocation", crop =>
            {
                _cropped = 0;
                setting.Value = crop;
            }, Valid);
        }
        finally
        {
            setting.Value = initial;
            VrCamera.CloudViewportPatch.Diagnostic = null;
            _paintCloudMargins = _paintControl = false;
        }
    }

    private static void EndCloudRegion(RasterGraphContext context)
    {
        if (_cloudHalf != 0) context.cmd.DisableScissorRect();
    }

    // Deliberately introduce a receiver and a shadow-only caster into the
    // nearest world cascade. A false empty status rules out a status-only skip.
    private IEnumerator CasterTest(Camera main)
    {
        var displays = new List<XRDisplaySubsystem>();
        SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        var shader = Shader.Find("Universal Render Pipeline/Lit");
        if (display == null || shader == null) { _surveyFailure = "Missing test display or lit shader"; yield break; }
        using var survey = new ShadowSurvey(main);
        var material = new Material(shader);
        var receiver = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var caster = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var end = new WaitForEndOfFrame();
        var scale = Time.timeScale;
        Time.timeScale = 0;
        try
        {
            var sun = LevelInfo.i.sun;
            var centre = main.transform.position + main.transform.forward * 20f;
            var normal = (-main.transform.forward - sun.transform.forward).normalized;
            foreach (var obj in new[] { receiver, caster })
            {
                obj.GetComponent<Collider>().enabled = false;
                obj.GetComponent<Renderer>().sharedMaterial = material;
            }
            receiver.transform.SetPositionAndRotation(centre, Quaternion.LookRotation(normal));
            receiver.transform.localScale = new Vector3(12, 12, .1f);
            receiver.GetComponent<Renderer>().shadowCastingMode = ShadowCastingMode.Off;
            caster.transform.position = centre - sun.transform.forward * 4;
            caster.transform.localScale = Vector3.one * 2;
            var renderer = caster.GetComponent<Renderer>();
            renderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            var path = Path.Combine(_output, "caster.txt");
            File.WriteAllText(path, $"pass={material.FindPass("ShadowCaster")} sun={sun.shadows} mask={sun.cullingMask:X8}\n");
            foreach (var mode in new[] { "absent", "present", "omitted", "restored" })
            {
                renderer.enabled = mode != "absent";
                survey.Omit = mode == "omitted" ? 0 : -1;
                var before = survey.NearEmpty;
                for (var i = 0; i < 6; i++) yield return end;
                File.AppendAllText(path, $"{mode} empty={survey.NearEmpty - before} visible={renderer.isVisible}\n");
                for (var eye = 0; eye < 2; eye++) SaveEye(display, eye, mode);
            }
            survey.Save(_output);
        }
        finally
        {
            Time.timeScale = scale;
            Destroy(caster);
            Destroy(receiver);
            Destroy(material);
        }
    }

    private static void LogVolumeConsumers(Camera camera, string path)
    {
        using var log = File.CreateText(path);
        var materials = new List<Material>();
        foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
        {
            if (r == null || !r.gameObject.scene.IsValid()) continue;
            r.GetSharedMaterials(materials);
            foreach (var m in materials)
            {
                if (m == null || m.shader == null || m.shader.name is not
                    ("Shader Graphs/MeshLight" or "Shader Graphs/mushroomCloud" or
                     "Shader Graphs/mushroomCloud_ufo" or "Shader Graphs/nuclearFireball" or
                     "Shader Graphs/shockwave_shader" or "Shader Graphs/surf")) continue;
                log.WriteLine($"{m.shader.name} {r.name} active={r.gameObject.activeInHierarchy && r.enabled} " +
                    $"visible={r.isVisible} inMask={(camera.cullingMask & (1 << r.gameObject.layer)) != 0} bounds={r.bounds}");
            }
        }
    }

    // Deliberate visual omissions for cost attribution only. Keep these separate
    // from the live benchmark and restore every setting before leaving the player.
    private IEnumerator SurveyRenderCosts(Camera main, BenchmarkTargetProbe probe, int width, int height, string survey)
    {
        var world = main.GetUniversalAdditionalCameraData();
        var cockpit = world.cameraStack.Find(c => c != null && c.name == "cockpitRenderer").GetUniversalAdditionalCameraData();
        var post = world.cameraStack.Find(c => c != null && c.name == "postProcessingRenderer").GetUniversalAdditionalCameraData();
        var features = (List<ScriptableRendererFeature>)AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures")
            .GetValue(world.scriptableRenderer);
        var tests = new List<(string, Action<bool>)> { ("reference", _ => { }) };
        using var geometry = survey is "geometry" or "raster"
            ? new GeometrySurvey(main, tests, survey == "raster") : null;
        using var postCosts = survey == "post"
            ? new PostCostSurvey() : null;
        using var cascades = survey == "cascades"
            ? new ShadowSurvey(main) : null;
        var regions = survey == "regions";
        var empty = survey == "empty";
        var clouds = survey == "clouds" || empty;
        var volume = survey == "volume";
        var displays = new List<XRDisplaySubsystem>();
        if (volume) SubsystemManager.GetSubsystems(displays);
        var display = displays.Find(d => d.running);
        var patch = new Harmony("novr.diagnostics.clouds");
        var path = Path.Combine(_output, geometry != null ? survey + ".txt" : postCosts != null ? "post-stages.txt" : cascades != null ? "cascade-costs.txt" : regions ? "cloud-regions.txt" : empty ? "empty-costs.txt" : clouds ? "cloud-costs.txt" : volume ? "volume-costs.txt" : "render-costs.txt");
        var end = new WaitForEndOfFrame();
        var scale = Time.timeScale;
        Time.timeScale = 0;
        try
        {
            if (postCosts != null)
            {
                string label = "";
                foreach (var stage in new[] { "final", "HUD", "post", "bloom" })
                {
                    var step = tests.Count;
                    label += (step > 1 ? " + " : "") + stage;
                    tests.Add((label, active => PostCostSurvey.Omit = active ? 0 : step));
                }
                tests.Add(tests[3]);
                tests.Add(tests[2]);
                tests.Add(tests[1]);
            }
            else if (volume)
            {
                LogVolumeConsumers(main, Path.Combine(_output, "cloud-consumers.txt"));
                var feature = features.Find(f => f is VolumetricCloudFeature && f.isActive);
                var quality = (VolumetricCloudQualitySettings)AccessTools.Field(typeof(VolumetricCloudFeature), "qualitySettings").GetValue(feature);
                if (quality == null || !quality.enableCloudDepth || display == null)
                    throw new InvalidOperationException("Volume comparison needs active clouds, cloud depth and XR.");
                File.WriteAllText(path, $"scale={quality.renderScale} pixelSize={quality.cloudDepthPixelSize} slices={quality.cloudDepthSlices}\n");
                tests.Add(("volume", active => quality.enableCloudDepth = active));
                tests.Add(tests[1]);
            }
            else if (cascades != null)
            {
                for (int i = 0; i < 3; i++)
                {
                    int slice = i;
                    tests.Add(($"world cascade {i}", active => cascades.Omit = active ? -1 : slice));
                }
                tests.Add(tests[0]);
                tests.Add(tests[3]);
                tests.Add(tests[2]);
                tests.Add(tests[1]);
            }
            else if (regions)
            {
                var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
                var target = AccessTools.Field(AccessTools.Inner(pass, "RasterPassData"), "cloudTexture");
                _cloudTarget = AccessTools.FieldRefAccess<object, TextureHandle>(target);
                _omitCloudStages = 1;
                patch.Patch(AccessTools.Method(pass, "ExecuteComposite"),
                    prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(CompositeProbe)));
                patch.Patch(AccessTools.Method(pass, "ExecuteRaymarch"),
                    prefix: new HarmonyMethod(typeof(HudRenderTest), nameof(BeginCloudRegion)),
                    postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(EndCloudRegion)));
                tests.Add(("bottom", active => _cloudHalf = active ? 0 : 1));
                tests.Add(("top", active => _cloudHalf = active ? 0 : -1));
                tests.Add(tests[0]);
                tests.Add(tests[2]);
                tests.Add(tests[1]);
            }
            else if (clouds)
            {
                var pass = AccessTools.Inner(typeof(VolumetricCloudFeature), "CloudPass");
                void Hook(string name, string probeName) => patch.Patch(AccessTools.Method(pass, name),
                    prefix: new HarmonyMethod(typeof(HudRenderTest), probeName));
                Hook("ExecuteComposite", nameof(CompositeProbe));
                Hook("ExecuteRaymarch", nameof(RaymarchProbe));
                Hook("ExecuteCloudDepth", nameof(VolumeProbe));
                // Omit consumers first so no shader samples an unwritten raymarch texture.
                tests.Add(("composite", active => _omitCloudStages = active ? 0 : 1));
                if (empty)
                {
                    patch.Patch(AccessTools.Method(pass, "PrepareRaymarchProperties"),
                        postfix: new HarmonyMethod(typeof(HudRenderTest), nameof(EmptyMarchProbe)));
                    void Set(bool restore, int mode)
                    {
                        _emptyMode = restore ? 0 : mode;
                        _omitCloudStages = restore ? 0 : 1;
                    }
                    tests.Add(("composite, empty profile", restore => Set(restore, 1)));
                    tests.Add(("composite, empty profile one step", restore => Set(restore, 2)));
                    tests.Add(("composite + raymarch", active => _omitCloudStages = active ? 0 : 2));
                    tests.Add(tests[3]);
                }
                else
                {
                    tests.Add(("composite + raymarch", active => _omitCloudStages = active ? 0 : 2));
                    tests.Add(("composite + raymarch + volume", active => _omitCloudStages = active ? 0 : 3));
                }
                tests.Add(tests[2]);
                tests.Add(tests[1]);
            }
            else if (geometry == null)
            {
                if (world.renderShadows) tests.Add(("world shadows", active => world.renderShadows = active));
                if (cockpit.renderShadows) tests.Add(("cockpit shadows", active => cockpit.renderShadows = active));
                if (post.renderPostProcessing) tests.Add(("post processing", active => post.renderPostProcessing = active));
                foreach (var feature in features)
                    if (feature != null && feature.isActive)
                        tests.Add((feature.GetType().Name, feature.SetActive));
            }
            for (int j = 0; j <= tests.Count; j++)
            {
                var (name, change) = tests[j % tests.Count];
                change(false);
                try
                {
                    yield return new WaitForSecondsRealtime(1);
                    yield return end;
                    var profile = new FrameProfile();
                    geometry?.Reset();
                    postCosts?.Reset();
                    int frames = 0;
                    if (cascades != null) cascades.Skipped = 0;
                    _emptyMarchCalls = _composites = _raymarches = _volumes = 0;
                    var start = Time.realtimeSinceStartupAsDouble;
                    var previous = start;
                    while (previous - start < 3)
                    {
                        yield return end;
                        var now = Time.realtimeSinceStartupAsDouble;
                        if (!probe.Matches(width, height, true, false) || (_profileClouds != null &&
                            !(OmitRebuild ? _profileClouds.Valid(false) : _profileClouds.Matches(true))))
                        {
                            _surveyFailure = $"Missing stereo or cloud views for {name}";
                            File.AppendAllText(path, _surveyFailure + "\n");
                            yield break;
                        }
                        frames++;
                        profile.Record((now - previous) * 1000);
                        previous = now;
                    }
                    if (volume)
                        for (var eye = 0; eye < 2; eye++)
                            SaveEye(display!, eye, new[] { "reference", "volume", "volume2", "reference2" }[j]);
                    if (geometry != null)
                    {
                        File.AppendAllText(path, geometry.Summary + " ");
                        if (!geometry.Complete(frames)) _surveyFailure = $"Missing geometry during {name}";
                    }
                    if (postCosts != null)
                    {
                        File.AppendAllText(path, $"calls={postCosts.Counts} ");
                        if (!postCosts.Complete(frames)) _surveyFailure = $"Missing post passes during {name}";
                    }
                    if (cascades != null)
                    {
                        File.AppendAllText(path, $"omitted={cascades.Skipped} ");
                        if ((name == "reference") != (cascades.Skipped == 0))
                            _surveyFailure = $"Unexpected cascade omission count for {name}";
                    }
                    if (regions)
                    {
                        File.AppendAllText(path, $"viewport={_cloudSize} calls={_composites}/{_raymarches} ");
                        if (_raymarches == 0 || _composites != _raymarches || _cloudSize.y <= 1)
                            _surveyFailure = $"Invalid cloud region during {name}";
                    }
                    if (clouds)
                    {
                        File.AppendAllText(path, $"calls={_composites}/{_raymarches}/{_volumes} ");
                        if (empty)
                        {
                            File.AppendAllText(path, $"profile={_emptyMarchCalls} ");
                            if (_emptyMarchCalls != (_emptyMode == 0 ? 0 : frames*2) || _raymarches != frames*2)
                                _surveyFailure = $"Unexpected empty profile invocation count for {name}";
                        }
                        if (_composites == 0 || _raymarches == 0 || _volumes == 0)
                            _surveyFailure = $"Missing cloud pass during {name}";
                    }
                    File.AppendAllText(path, $"{(geometry != null || name == "reference" ? name : "without " + name)}: {profile.Report()}\n");
                }
                finally { change(true); }
            }
        }
        finally
        {
            Time.timeScale = scale;
            cascades?.Save(_output);
            if (clouds || regions) patch.UnpatchSelf();
            _emptyMode = _omitCloudStages = _cloudHalf = 0;
            _cloudTarget = null!;
        }
    }
}
