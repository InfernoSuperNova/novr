using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using NOVR.Patches.HUD.Map;
using TMPro;
using NOVR.VrUi.HarmonyPatches;
using UnityEngine;
using UnityEngine.Sprites;
using UnityEngine.UI;
using NOVR.VrUi.SpecialBehavior;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CaptureInstruments(FlightHud flight, Camera camera, Action<bool> complete,
        bool compareMarkerStyle = false)
    {
        var report = Path.Combine(_output, "novr-instruments.txt");
        File.WriteAllText(report, "Each active group is compared with its CanvasGroup alpha set to zero, then restored.\n");
        var passed = true;
        foreach (var (name, subject) in InstrumentGroups(flight))
        {
            if (name == "hmd-bearing")
                yield return CaptureLegacyBearing(name, flight, camera, report, result => passed &= result);
            else if (name == "pitch-ladders")
                yield return CapturePitchWindow("aircraft-pitch", subject, camera, report, near: false, result => passed &= result);
            else if (compareMarkerStyle && name is "nose-indicator" or "designator")
                yield return CompareMarkerStyle(name, subject, camera, report, result => passed &= result);
            else
                yield return CaptureCanvasGroup(name, subject, camera, report, result => passed &= result);
        }
        complete(passed);
    }

    private IEnumerator CaptureLegacyBearing(string name, FlightHud flight, Camera camera, string report, Action<bool> complete)
    {
        var hmd = SceneSingleton<HeadMountedDisplay>.i;
        var bearing = hmd == null ? null : AccessTools.Field(typeof(HeadMountedDisplay), "bearing")?.GetValue(hmd) as HUDApp;
        var center = flight.transform.Find("HUDCenter");
        if (hmd == null || bearing == null || center == null)
        {
            File.AppendAllText(report, $"{name}: stock visibility state unavailable.\n");
            complete(false);
            yield break;
        }

        var telemetry = AccessTools.Field(typeof(HeadMountedDisplay), "telemetryVisible")?.GetValue(hmd) is true;
        var threshold = AccessTools.Field(typeof(HeadMountedDisplay), "hideDistance")?.GetValue(hmd);
        if (threshold is not float hideDistance)
        {
            complete(false);
            yield break;
        }
        var distance = Vector3.Distance(center.position, bearing.transform.position);
        var expected = telemetry && !FastMath.InRange(center.position, bearing.transform.position, hideDistance);
        var shown = bearing.gameObject.activeInHierarchy;
        File.AppendAllText(report, $"{name}: telemetry={telemetry}, stock hide distance={hideDistance:F2}, " +
                                  $"separation={distance:F2}, expected active={expected}, actual={shown}.\n");
        if (expected && shown)
            yield return CaptureCanvasGroup(name, bearing.transform, camera, report, complete);
        else
            complete(expected == shown);
    }

    private IEnumerator CapturePitchWindow(string name, Transform? subject, Camera camera, string report, bool near,
        Action<bool> complete)
    {
        var pixelsPassed = false;
        yield return CaptureCanvasGroup(name, subject, camera, report, passed => pixelsPassed = passed);
        var graphic = subject != null ? subject.GetComponentInChildren<PitchLadderGraphic>() : null;
        var mesh = graphic != null ? graphic.canvasRenderer.GetMesh() : null;
        if (graphic == null || mesh == null)
        {
            complete(false);
            yield break;
        }

        var expectedRadius = near ? NOVRFlightHudBehavior.Radius : HudCueProjection.Radius;
        var visible = 0;
        var wrongRadius = 0;
        var furthestError = 0f;
        foreach (var vertex in mesh.vertices)
        {
            var world = graphic.transform.TransformPoint(vertex);
            if (!IsInView(world)) continue;
            visible++;
            var error = Mathf.Abs(Vector3.Distance(camera.transform.position, world) - expectedRadius);
            furthestError = Mathf.Max(furthestError, error);
            if (error >= .5f) wrongRadius++;
        }
        var labels = new List<TMP_Text>();
        foreach (var label in graphic.GetComponentsInChildren<TMP_Text>())
            if (label.isActiveAndEnabled && int.TryParse(label.text, out _) && IsInView(label.transform.position) &&
                Mathf.Abs(Vector3.Distance(camera.transform.position, label.transform.position) - expectedRadius) < .5f)
                labels.Add(label);
        File.AppendAllText(report, $"{name}: {visible} in-view stroke vertices at expected radius {expectedRadius:F2} m, " +
                                  $"{wrongRadius} outside radial tolerance, maximum error {furthestError:F2} m, " +
                                  $"{labels.Count} in-view numeric labels.\n");
        var numbersPassed = false;
        if (labels.Count > 0)
            yield return CapturePitchNumbers(name, camera, labels, report, passed => numbersPassed = passed);
        complete(pixelsPassed && visible >= 4 && wrongRadius == 0 && numbersPassed);

        bool IsInView(Vector3 point)
        {
            var viewport = camera.WorldToViewportPoint(point);
            return viewport.z > 0 && viewport.x is > 0 and < 1 && viewport.y is > 0 and < 1;
        }
    }

    private IEnumerator CapturePitchNumbers(string name, Camera camera, List<TMP_Text> labels, string report, Action<bool> complete)
    {
        var groups = new List<(CanvasGroup Group, float Alpha, bool Created)>(labels.Count);
        foreach (var label in labels)
        {
            var group = label.GetComponent<CanvasGroup>();
            var created = group == null;
            if (group == null) group = label.gameObject.AddComponent<CanvasGroup>();
            groups.Add((group, group.alpha, created));
        }

        try
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            var shown = CaptureScreenPixels($"instrument-{name}-numbers-visible");
            foreach (var (group, _, _) in groups) group.alpha = 0;
            yield return null;
            yield return new WaitForEndOfFrame();
            var hidden = CaptureScreenPixels($"instrument-{name}-numbers-hidden");
            foreach (var (group, alpha, _) in groups) group.alpha = alpha;
            yield return null;
            yield return new WaitForEndOfFrame();
            var restored = CaptureScreenPixels($"instrument-{name}-numbers-restored");
            var mask = PitchGlyphPixels(labels, camera);
            int changed = 0;
            foreach (int i in mask)
                if (Difference(shown[i], hidden[i]) >= 24 && Difference(restored[i], hidden[i]) >= 24 &&
                    Difference(shown[i], restored[i]) <= 8) changed++;
            File.AppendAllText(report, $"{name} numbers: {changed} confirmed pixels.\n");
            var fadePassed = true;
            if (Environment.GetEnvironmentVariable("NOVR_CHECK_PITCH_FADE") == "1")
                yield return CheckPitchFade(name, labels, mask, hidden, report, result => fadePassed = result);
            complete(changed >= 4 && fadePassed);
        }
        finally
        {
            foreach (var (group, alpha, created) in groups)
            {
                group.alpha = alpha;
                if (created) Destroy(group);
            }
        }
    }

    // Restrict both tests to the projected character quads. The cockpit
    // display continues animating even while the simulation is paused.
    private static HashSet<int> PitchGlyphPixels(List<TMP_Text> labels, Camera camera)
    {
        var mask = new HashSet<int>();
        foreach (var label in labels)
        {
            var info = label.textInfo;
            for (int i = 0; i < info.characterCount; i++)
            {
                var glyph = info.characterInfo[i];
                if (!glyph.isVisible) continue;
                var vertices = info.meshInfo[glyph.materialReferenceIndex].vertices;
                Vector2 min = Vector2.positiveInfinity, max = Vector2.negativeInfinity;
                for (int j = 0; j < 4; j++)
                {
                    var world = label.transform.TransformPoint(vertices[glyph.vertexIndex + j]);
                    Vector2 p = camera.WorldToScreenPoint(world);
                    min = Vector2.Min(min, p);
                    max = Vector2.Max(max, p);
                }
                int right = Mathf.Min(Screen.width, Mathf.CeilToInt(max.x) + 1);
                int top = Mathf.Min(Screen.height, Mathf.CeilToInt(max.y) + 1);
                for (int y = Mathf.Max(0, Mathf.FloorToInt(min.y) - 1); y < top; y++)
                for (int x = Mathf.Max(0, Mathf.FloorToInt(min.x) - 1); x < right; x++)
                    mask.Add(y * Screen.width + x);
            }
        }
        return mask;
    }

    private IEnumerator CheckPitchFade(string name, List<TMP_Text> labels, HashSet<int> mask, Color32[] hidden,
        string report, Action<bool> complete)
    {
        // Apply the two paths at the same intermediate opacity after LateUpdate.
        // Bracket the new path with the original so unrelated motion is excluded.
        var reference = true;
        void Fade()
        {
            foreach (var label in labels)
            {
                var tint = label.color;
                if (reference)
                {
                    tint.a = .5f;
                    label.color = tint;
                    label.canvasRenderer.SetAlpha(1);
                }
                else PitchLadderGraphic.SetLabelTint(label, tint, .5f);
            }
        }
        Canvas.preWillRenderCanvases += Fade;
        try
        {
            var samples = new Color32[3][];
            for (int i=0;i<3;i++)
            {
                reference = i != 1;
                yield return null;
                yield return new WaitForEndOfFrame();
                samples[i] = CaptureScreenPixels($"instrument-{name}-fade-{i}");
            }
            int pixels=0, errors=0;
            foreach (int i in mask)
            {
                var a=samples[0][i];
                var b=samples[1][i];
                var c=samples[2][i];
                if (Difference(a,c)>8 || Math.Max(Difference(a,hidden[i]), Difference(b,hidden[i]))<24) continue;
                pixels++;
                if (Difference(a,b)>8 && Difference(c,b)>8) errors++;
            }
            File.AppendAllText(report, $"{name} half opacity: {pixels} stable pixels, {errors} outside tolerance.\n");
            complete(pixels >= 4 && errors == 0);
        }
        finally { Canvas.preWillRenderCanvases -= Fade; }
    }

    private IEnumerator CaptureHeadFollowing(FlightHud flight, RectTransform tape, Camera camera, Camera clipped,
        Action<Camera> setEye, Action<bool> complete)
    {
        var report = Path.Combine(_output, "novr-instruments.txt");
        var rotation = clipped.transform.rotation;
        var originalScale = Time.timeScale;
        var passed = true;
        try
        {
            clipped.transform.rotation = camera.transform.rotation;
            Time.timeScale = 0;
            yield return null;
            yield return new WaitForEndOfFrame();
            yield return CapturePitchWindow("visor-pitch", flight.transform.Find("NOVR_PitchCompassSlices"), camera,
                report, near: true, result => passed &= result);
            yield return CaptureLegacyBearing("hmd-bearing-head-following", flight, camera, report, result => passed &= result);
            yield return CheckBearingStereo(tape, camera, setEye, result => passed &= result);
        }
        finally
        {
            Time.timeScale = originalScale;
            clipped.transform.rotation = rotation;
        }
        complete(passed);
    }

    private IEnumerator CompareMarkerStyle(string name, Transform? subject, Camera camera, string report,
        Action<bool> complete)
    {
        yield return CaptureCanvasGroup(name, subject, camera, report, _ => { });
        var graphic = subject != null ? subject.GetComponent<Image>() : null;
        if (graphic == null || !graphic.isActiveAndEnabled)
        {
            complete(false);
            yield break;
        }

        File.AppendAllText(report, DescribeCue(name, graphic, camera));
        var nose = name == "nose-indicator";
        var style = graphic.gameObject.AddComponent<CanvasSightStyleExperiment>();
        style.MinimumWidthAt480 = nose ? 16 : 12;
        style.PreserveAspect = true;
        style.TintNeutralVertices = true;
        graphic.SetVerticesDirty();
        try
        {
            // The first comparison schedules its temporary CanvasGroup for
            // destruction. Let Unity remove it before the second comparison.
            yield return null;
            var visible = false;
            yield return CaptureCanvasGroup(name + "-styled", subject, camera, report, passed => visible = passed);
            var mesh = graphic.canvasRenderer.GetMesh();
            var position = mesh != null ? graphic.transform.TransformPoint(mesh.bounds.center) : Vector3.zero;
            var radius = Vector3.Distance(camera.transform.position, position);
            var expectedRadius = nose ? HudCueProjection.Radius : NOVRFlightHudBehavior.Radius;
            var correctDepth = mesh != null && mesh.vertexCount > 0 && Mathf.Abs(radius - expectedRadius) < .1f;
            File.AppendAllText(report, $"{name} styled rendered radius {radius:F2} m, expected {expectedRadius:F2} m.\n");
            complete(visible && correctDepth);
        }
        finally
        {
            style.enabled = false;
            Destroy(style);
        }
    }

    private IEnumerator CaptureCanvasGroup(string name, Transform? subject, Camera camera, string report,
        Action<bool> complete)
    {
        if (subject == null || !subject.gameObject.activeInHierarchy)
        {
            File.AppendAllText(report, $"{name}: missing or inactive in this scenario.\n");
            complete(false);
            yield break;
        }

        var graphic = subject.GetComponentInChildren<Graphic>();
        var graphicMesh = graphic != null ? graphic.canvasRenderer.GetMesh() : null;
        var center = graphic != null ? graphic.transform.TransformPoint(
            graphicMesh != null && graphicMesh.vertexCount > 0 ? graphicMesh.bounds.center : graphic.rectTransform.rect.center)
            : subject.position;
        var viewport = camera.WorldToViewportPoint(center);
        var group = subject.GetComponent<CanvasGroup>();
        var ownedGroup = group == null;
        if (group == null) group = subject.gameObject.AddComponent<CanvasGroup>();
        var alpha = group.alpha;
        int changed;
        float visibleAlpha, hiddenAlpha;
        try
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            visibleAlpha = graphic != null ? graphic.canvasRenderer.GetInheritedAlpha() : alpha;
            var shown = CaptureScreenPixels("instrument-" + name + "-visible");
            group.alpha = 0;
            yield return null;
            yield return new WaitForEndOfFrame();
            hiddenAlpha = graphic != null ? graphic.canvasRenderer.GetInheritedAlpha() : group.alpha;
            var hidden = CaptureScreenPixels("instrument-" + name + "-hidden");
            group.alpha = alpha;
            yield return null;
            yield return new WaitForEndOfFrame();
            var restored = CaptureScreenPixels("instrument-" + name + "-restored");
            changed = StableColorDifferences(shown, hidden, restored);
        }
        finally
        {
            group.alpha = alpha;
            if (ownedGroup) Destroy(group);
        }

        File.AppendAllText(report, $"{name}: {changed} confirmed pixels in {Screen.width}x{Screen.height}, " +
            $"viewport={viewport}, alpha {visibleAlpha:F2} to {hiddenAlpha:F2}.\n");
        complete(changed >= 4 && visibleAlpha > .01f && hiddenAlpha < .01f);
    }

    private static (string Name, Transform? Subject)[] InstrumentGroups(FlightHud flight)
    {
        var root = flight.transform;
        var extras = SceneSingleton<HUDAppManager>.i?.transform;
        var panel = root.Find("HUDCenter/TopRightPanel");
        var tape = root.Find("HUDCenter/compass/NOVR Bearing Tape");
        return new (string, Transform?)[]
        {
            ("pitch-ladders", root.Find("NOVR_PitchCompassSlices")),
            ("bearing-tape", tape),
            ("bearing-aircraft-marker", tape?.Find("Aircraft heading")),
            ("bearing-view-marker", tape?.Find("View bearing")),
            ("nose-indicator", root.Find("HUDCenter/waterline")),
            ("hmd-bearing", root.Find("HMDCenter/Bearing")),
            ("minimap", SceneSingleton<global::DynamicMap>.i?.transform),
            ("designator", root.GetComponentInChildren<NOVRTargetDesignatorBehavior>()?.transform),
            ("throttle", extras?.Find("throttleGauge_AB") ?? extras?.Find("throttleGauge")),
            ("airspeed", extras?.Find("speedGauge")),
            ("altitude", extras?.Find("Altitude")),
            ("aoa", extras?.Find("AoAGauge/AOA")),
            ("mach", extras?.Find("machIndicator/MachDisplay")),
            ("g-force", extras?.Find("Gindicator")),
            ("weapon-readout", panel?.Find("weaponPanel")),
            ("countermeasure-readout", panel?.Find("countermeasuresBackground"))
        };
    }

    private IEnumerator CheckDockingTransition(FlightHud flight, Camera camera, Action<bool> complete,
        Func<RectTransform, IEnumerator>? inspectHeadFollowing = null)
    {
        var aircraftHud = flight.transform.Find("HUDCenter");
        var layout = aircraftHud?.GetComponent<NoVrHudBehavior>();
        var tape = aircraftHud?.Find("compass/NOVR Bearing Tape") as RectTransform;
        if (layout == null || tape == null)
        {
            complete(false);
            yield break;
        }

        var originalRotation = camera.transform.rotation;
        var originalScale = Time.timeScale;
        var report = Path.Combine(_output, "novr-docking.txt");
        var near = NOVRFlightHudBehavior.Radius;
        float forward, offAxis, returned;
        try
        {
            Time.timeScale = 1;
            yield return new WaitForSecondsRealtime(.65f);
            yield return new WaitForEndOfFrame();
            forward = Vector3.Distance(camera.transform.position, tape.position);

            var horizontalHalfFov = Mathf.Atan(Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * .5f) * camera.aspect) * Mathf.Rad2Deg;
            var turn = Mathf.Clamp(Mathf.Max(PlayerSettings.hmdDockAngle + 15, horizontalHalfFov + 22), 45, 85);
            camera.transform.rotation = originalRotation * Quaternion.Euler(0, turn, 0);
            yield return new WaitForSecondsRealtime(.65f);
            yield return new WaitForEndOfFrame();
            offAxis = Vector3.Distance(camera.transform.position, tape.position);
            CaptureScreenPixels("instrument-docking-look-away");
            if (inspectHeadFollowing != null)
                yield return inspectHeadFollowing(tape);

            camera.transform.rotation = originalRotation;
            yield return new WaitForSecondsRealtime(.65f);
            yield return new WaitForEndOfFrame();
            returned = Vector3.Distance(camera.transform.position, tape.position);
            CaptureScreenPixels("instrument-docking-look-forward");
        }
        finally
        {
            camera.transform.rotation = originalRotation;
            Time.timeScale = originalScale;
        }

        File.WriteAllText(report, $"Actual bearing tape radius: aircraft {forward:F2} m, head-following {offAxis:F2} m, returned {returned:F2} m.");
        complete(Mathf.Abs(forward - 100) < .1f && Mathf.Abs(offAxis - near) < .1f && Mathf.Abs(returned - 100) < .1f);
    }

    private IEnumerator CheckMapTransition(Action<bool> complete, Camera? pixelCamera = null)
    {
        var map = SceneSingleton<global::DynamicMap>.i;
        if (map == null || map.maximizedMapCanvas == null)
        {
            complete(false);
            yield break;
        }

        var mapType = typeof(DynamicMapRotationSafePatch);
        var scope = new Harmony("novr.diagnostics.map-transition");
        var patches = pixelCamera == null
            ? new[] { "MinimizePatch", "MaximizePatch" }
            : new[] { "MinimizePatch", "MaximizePatch", "CenterMinimizedMapPatch", "UpdatePatch" };
        foreach (var name in patches)
        {
            var patch = AccessTools.Inner(mapType, name);
            if (patch != null) scope.CreateClassProcessor(patch).Patch();
        }
        var fullMap = map.maximizedMapCanvas;
        AttachMapBehaviors(map, fullMap, installMapBehavior: pixelCamera != null);
        var minimizedAnchor = DynamicMapRotationSafePatch.GetMinimapAnchor(map);
        var report = Path.Combine(_output, "novr-map-transition.txt");
        var originalCameraPosition = pixelCamera != null ? pixelCamera.transform.position : Vector3.zero;
        var focusedProfile = System.Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-map";
        File.WriteAllText(report, "Live map transition.\n");
        try
        {
            var pixelsPassed = true;
            if (pixelCamera != null)
            {
                yield return null;
                yield return new WaitForEndOfFrame();
                WriteMapPose("Initial");
                if (focusedProfile) WriteMapTextureSample("Initial minimap", map, report);
                var initialParent = IsAtMinimapAnchor();
                File.AppendAllText(report, $"Initial minimap follows HUDMapAnchor: {initialParent}.\n");
                pixelsPassed &= initialParent;
                yield return CaptureCanvasGroup("minimap-initial", map.transform, pixelCamera, report,
                    passed => pixelsPassed &= passed);
                yield return CheckMapAtlas("minimap-initial-atlas", map, report, passed => pixelsPassed &= passed,
                    cropCamera: pixelCamera);
            }

            if (focusedProfile && pixelCamera != null)
            {
                // Exercise the placement even when the short mission has
                // not yet crossed a floating-origin boundary on its own.
                pixelCamera.transform.position += new Vector3(-384, 0, -1024);
                File.AppendAllText(report, $"Applied synthetic origin shift. HUD camera: {pixelCamera.transform.position:F2}.\n");
            }
            map.Maximize();
            if (pixelCamera != null) WriteMapPose("Immediately after Maximize");
            yield return null;
            yield return new WaitForEndOfFrame();
            var opened = global::DynamicMap.mapMaximized &&
                         map.transform.IsChildOf(fullMap.transform) &&
                         Quaternion.Angle(map.transform.localRotation, Quaternion.identity) < .1f;
            File.AppendAllText(report, $"Opened: {opened}, parent: {map.transform.parent?.name}.\n");
            CaptureScreenPixels("instrument-map-open");
            if (pixelCamera != null)
            {
                WriteMapPose("Rendered full map");
                yield return CaptureCanvasGroup("full-map", map.transform, pixelCamera, report, passed => pixelsPassed &= passed);
                yield return CheckMapAtlas("full-map-atlas", map, report, passed => pixelsPassed &= passed);
                var depth = pixelCamera.WorldToViewportPoint(map.transform.position).z;
                pixelsPassed &= Mathf.Abs(depth - 3) < .05f;
            }

            map.Minimize();
            yield return null;
            yield return new WaitForEndOfFrame();
            var closed = IsAtMinimapAnchor() &&
                         Quaternion.Angle(map.transform.localRotation, Quaternion.identity) < .1f;
            File.AppendAllText(report, $"Closed: {closed}, parent: {map.transform.parent?.name}, expected: {minimizedAnchor?.name}, " +
                $"local tilt: {Quaternion.Angle(map.transform.localRotation, Quaternion.identity):F2} degrees.\n");
            CaptureScreenPixels("instrument-map-closed");
            if (pixelCamera != null)
            {
                WriteMapPose("Rendered minimap after close");
                yield return CaptureCanvasGroup("minimap-after-close", map.transform, pixelCamera, report,
                    passed => pixelsPassed &= passed);
                yield return CheckMapAtlas("minimap-closed-atlas", map, report, passed => pixelsPassed &= passed,
                    cropCamera: pixelCamera);
                if (focusedProfile && map.GetComponent<Canvas>() is { isRootCanvas: false })
                    yield return CompareMinimapCanvasRoot(map, pixelCamera, report);
                var profile = System.Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE");
                if (profile == "mission-map" && map.mapImage != null &&
                    map.mapImage.GetComponent<MaskableGraphic>() is { maskable: true } atlas)
                {
                    try
                    {
                        atlas.maskable = false;
                        yield return null;
                        yield return new WaitForEndOfFrame();
                        yield return CheckMapAtlas("minimap-atlas-without-mask", map, report, _ => { });
                    }
                    finally
                    {
                        atlas.maskable = true;
                    }
                    yield return null;
                    yield return new WaitForEndOfFrame();
                }
                if (map.mapImage == null)
                {
                    complete(false);
                    yield break;
                }
                var view = APIBus.MainCamera.transform;
                var originalRotation = view.rotation;
                var imageRotation = map.mapImage.transform.localEulerAngles.z;
                const float turn = 25;
                try
                {
                    view.rotation = Quaternion.AngleAxis(turn, Vector3.up) * originalRotation;
                    yield return null;
                    yield return new WaitForEndOfFrame();
                    var turned = Mathf.DeltaAngle(imageRotation, map.mapImage.transform.localEulerAngles.z);
                    pixelsPassed &= Mathf.Abs(turned - turn) <= .5f;
                    File.AppendAllText(report, $"Minimap atlas yaw for {turn:F0}° head turn: {turned:F2}°.\n");
                    CaptureScreenPixels("instrument-minimap-head-turn");
                    if (profile is "mission-map" or "mission-canvas-style")
                    {
                        // The full-map capture shows land south of North Boscali.
                        // Keep the aircraft fixed and aim the stock atlas there.
                        view.rotation = Quaternion.LookRotation(Vector3.back);
                        yield return null;
                        yield return new WaitForEndOfFrame();
                        if (focusedProfile) WriteMapTextureSample("South-facing minimap", map, report);
                        yield return CheckMapAtlas("minimap-south-atlas", map, report, passed => pixelsPassed &= passed,
                            cropCamera: pixelCamera);
                    }
                }
                finally
                {
                    view.rotation = originalRotation;
                }
            }
            complete(opened && closed && pixelsPassed);
        }
        finally
        {
            if (focusedProfile && pixelCamera != null)
                pixelCamera.transform.position = originalCameraPosition;
            scope.UnpatchSelf();
        }

        bool IsAtMinimapAnchor()
        {
            if (minimizedAnchor == null || global::DynamicMap.mapMaximized) return false;
            var attached = map.transform.parent == minimizedAnchor ||
                           map.TryGetComponent<NOVRDynamicMapBehavior>(out var behavior) &&
                           behavior.FollowsAnchor(minimizedAnchor);
            return attached && Vector3.Distance(map.transform.position, minimizedAnchor.position) < .01f &&
                   Quaternion.Angle(map.transform.rotation, minimizedAnchor.rotation) < .1f;
        }

        void WriteMapPose(string phase)
        {
            var graphics = map.mapImage != null ? map.mapImage.GetComponent<Graphic>() : null;
            var mesh = graphics != null ? graphics.canvasRenderer.GetMesh() : null;
            var colors = mesh != null ? mesh.colors32 : null;
            File.AppendAllText(report, $"{phase}: active={map.isActiveAndEnabled}, atlas active={graphics?.isActiveAndEnabled}, " +
                                      $"culled={graphics?.canvasRenderer.cull}, alpha={graphics?.canvasRenderer.GetInheritedAlpha()}, " +
                                      $"canvas={graphics?.canvas?.name}, mode={graphics?.canvas?.renderMode}, " +
                                      $"atlas rect={graphics?.rectTransform.rect}, " +
                                      $"texture={graphics?.mainTexture?.name}, shader={graphics?.materialForRendering?.shader?.name}, " +
                                      $"tint={graphics?.color}, renderer tint={graphics?.canvasRenderer.GetColor()}, " +
                                      $"vertices={mesh?.vertexCount}, first vertex RGBA={(colors?.Length > 0 ? colors[0].ToString() : "unavailable")}.\n");
            for (var node = map.mapImage != null ? map.mapImage.transform : map.transform; node != null; node = node.parent)
                File.AppendAllText(report, $"  {node.name}: world={node.position:F3}, local={node.localPosition:F3}, scale={node.lossyScale:F4}.\n");
        }
    }

    private IEnumerator CompareMinimapCanvasRoot(global::DynamicMap map, Camera camera, string report)
    {
        var canvas = map.GetComponent<Canvas>();
        if (canvas == null)
        {
            File.AppendAllText(report, "Independent minimap canvas comparison skipped. Map root has no Canvas.\n");
            yield break;
        }

        var behavior = map.GetComponent<NOVRDynamicMapBehavior>();
        var restoreBehavior = behavior != null && behavior.enabled;
        var root = map.transform;
        var parent = root.parent;
        var localPosition = root.localPosition;
        var localRotation = root.localRotation;
        var localScale = root.localScale;
        var worldPosition = root.position;
        var worldRotation = root.rotation;
        var worldScale = root.lossyScale;
        var sibling = root.GetSiblingIndex();
        var mode = canvas.renderMode;
        var overrideSorting = canvas.overrideSorting;
        var previousCamera = canvas.worldCamera;
        try
        {
            if (restoreBehavior) behavior!.enabled = false;
            File.AppendAllText(report, $"Nested canvas root={canvas.isRootCanvas}, mode={mode}, " +
                                      $"override sorting={overrideSorting}, world={worldPosition:F3}, scale={worldScale:F4}.\n");
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = camera;
            yield return null;
            yield return new WaitForEndOfFrame();
            yield return CheckMapAtlas("minimap-nested-world-canvas", map, report, _ => { });

            canvas.overrideSorting = true;
            yield return null;
            yield return new WaitForEndOfFrame();
            yield return CheckMapAtlas("minimap-nested-sorted-canvas", map, report, _ => { });
            canvas.overrideSorting = overrideSorting;

            root.SetParent(null, true);
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = camera;
            root.SetPositionAndRotation(worldPosition, worldRotation);
            root.localScale = worldScale;
            yield return null;
            yield return new WaitForEndOfFrame();
            File.AppendAllText(report, $"Independent canvas root={canvas.isRootCanvas}, world={root.position:F3}, " +
                                      $"scale={root.lossyScale:F4}, mode={canvas.renderMode}.\n");
            yield return CheckMapAtlas("minimap-independent-canvas", map, report, _ => { });
        }
        finally
        {
            root.SetParent(parent, false);
            root.SetSiblingIndex(sibling);
            canvas.renderMode = mode;
            canvas.overrideSorting = overrideSorting;
            canvas.worldCamera = previousCamera;
            root.SetLocalPositionAndRotation(localPosition, localRotation);
            root.localScale = localScale;
            if (restoreBehavior) behavior!.enabled = true;
        }
        yield return null;
        yield return new WaitForEndOfFrame();
    }

    private static void WriteMapTextureSample(string phase, global::DynamicMap map, string report)
    {
        var atlas = map.mapImage != null ? map.mapImage.GetComponent<Image>() : null;
        if (atlas == null || atlas.overrideSprite == null || map.mapBackground == null) return;

        var temporary = RenderTexture.GetTemporary(512, 512, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var previous = RenderTexture.active;
        var source = new Texture2D(512, 512, TextureFormat.RGBA32, false, true);
        try
        {
            Graphics.Blit(atlas.mainTexture, temporary);
            RenderTexture.active = temporary;
            source.ReadPixels(new Rect(0, 0, 512, 512), 0, 0);
            source.Apply();
            var crop = map.mapBackground.rectTransform;
            var extent = atlas.rectTransform.rect;
            var uv = DataUtility.GetOuterUV(atlas.overrideSprite);
            var count = 0;
            var alpha = 0f;
            var peakAlpha = 0f;
            var peakInk = 0f;
            for (var y = 0; y < 17; y++)
            for (var x = 0; x < 17; x++)
            {
                var point = crop.TransformPoint(Rect.NormalizedToPoint(crop.rect, new Vector2(x / 16f, y / 16f)));
                var local = atlas.rectTransform.InverseTransformPoint(point);
                if (!extent.Contains(local)) continue;
                var normalized = Rect.PointToNormalized(extent, local);
                var pixel = source.GetPixelBilinear(Mathf.Lerp(uv.x, uv.z, normalized.x), Mathf.Lerp(uv.y, uv.w, normalized.y));
                count++;
                alpha += pixel.a;
                peakAlpha = Mathf.Max(peakAlpha, pixel.a);
                peakInk = Mathf.Max(peakInk, pixel.a * pixel.maxColorComponent);
            }

            File.AppendAllText(report, $"{phase} source texture: {count}/289 samples inside the atlas, " +
                $"mean/peak alpha {(count > 0 ? alpha / count : 0):F3}/{peakAlpha:F3}, peak alpha-weighted RGB {peakInk:F3}.\n");
        }
        finally
        {
            RenderTexture.active = previous;
            Destroy(source);
            RenderTexture.ReleaseTemporary(temporary);
        }
    }

    private static void AttachMapBehaviors(global::DynamicMap map, Canvas fullMap, bool installMapBehavior)
    {
        if (!fullMap.TryGetComponent<NOVRGameplayUIBehaviour>(out _))
            fullMap.gameObject.AddComponent<NOVRGameplayUIBehaviour>();
        if (installMapBehavior && !map.TryGetComponent<NOVRDynamicMapBehavior>(out _))
            map.gameObject.AddComponent<NOVRDynamicMapBehavior>();
    }

    private IEnumerator CheckMapAtlas(string name, global::DynamicMap map, string report, Action<bool> complete,
        Camera? cropCamera = null)
    {
        var atlas = map.mapImage != null ? map.mapImage.GetComponent<Graphic>() : null;
        if (atlas == null || !atlas.isActiveAndEnabled)
        {
            File.AppendAllText(report, $"{name}: atlas missing or inactive.\n");
            complete(false);
            yield break;
        }

        var visible = CaptureScreenPixels("instrument-" + name + "-visible");
        Color32[] hidden;
        try
        {
            atlas.enabled = false;
            yield return null;
            yield return new WaitForEndOfFrame();
            hidden = CaptureScreenPixels("instrument-" + name + "-hidden");
        }
        finally
        {
            atlas.enabled = true;
        }
        yield return null;
        yield return new WaitForEndOfFrame();
        var restored = CaptureScreenPixels("instrument-" + name + "-restored");
        var crop = cropCamera != null ? ProjectMapAperture(cropCamera, map.mapBackground.rectTransform) : (Rect?)null;
        var pixels = 0;
        var outside = 0;
        var peak = 0;
        for (var i = 0; i < visible.Length; i++)
        {
            if (Difference(visible[i], restored[i]) > 8) continue;
            var contrast = Mathf.Min(Difference(visible[i], hidden[i]), Difference(restored[i], hidden[i]));
            peak = Mathf.Max(peak, contrast);
            if (contrast < 24) continue;
            pixels++;
            if (crop.HasValue && !crop.Value.Contains(new Vector2(i % Screen.width, i / Screen.width))) outside++;
        }
        File.AppendAllText(report, $"{name}: {pixels} confirmed atlas pixels, peak stable RGB difference {peak}" +
            (crop.HasValue ? $", {outside} pixels outside projected aperture {crop.Value}." : ".") + "\n");
        complete(pixels >= 4 && outside <= 2);
    }

    private static Rect ProjectMapAperture(Camera camera, RectTransform aperture)
    {
        var corners = new Vector3[4];
        aperture.GetWorldCorners(corners);
        var minimum = Vector2.one * float.PositiveInfinity;
        var maximum = Vector2.one * float.NegativeInfinity;
        foreach (var corner in corners)
        {
            var point = (Vector2)camera.WorldToScreenPoint(corner);
            minimum = Vector2.Min(minimum, point);
            maximum = Vector2.Max(maximum, point);
        }
        return Rect.MinMaxRect(minimum.x - 2, minimum.y - 2, maximum.x + 2, maximum.y + 2);
    }

    private static int StableColorDifferences(Color32[] visible, Color32[] hidden, Color32[] restored)
    {
        if (visible.Length != hidden.Length || visible.Length != restored.Length) return 0;
        int count = 0;
        for (int i = 0; i < visible.Length; i++)
        {
            if (Difference(visible[i], hidden[i]) >= 24 && Difference(restored[i], hidden[i]) >= 24 &&
                Difference(visible[i], restored[i]) <= 8) count++;
        }
        return count;
    }

    private static int Difference(Color32 a, Color32 b)
        => Math.Abs(a.r - b.r) + Math.Abs(a.g - b.g) + Math.Abs(a.b - b.b);
}
