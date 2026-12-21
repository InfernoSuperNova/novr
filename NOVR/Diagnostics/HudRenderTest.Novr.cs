using System;
using System.Collections;
using System.IO;
using System.Collections.Generic;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.Patches.HUD;
using NOVR.VrUi;
using NOVR.VrUi.SpecialBehavior;
using NuclearOption.PhysicalHUD;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

internal sealed partial class HudRenderTest
{
    private IEnumerator CaptureNovrGun(CombatHUD combat, WeaponStation gun, string stockResult, bool stockBombPassed)
    {
        var flight = SceneSingleton<FlightHud>.i;
        var mode = SceneSingleton<HUDModeManager>.i;
        var sceneCamera = SceneSingleton<CameraStateManager>.i?.mainCamera;
        if (flight == null || mode == null || sceneCamera == null)
        {
            Finish(false, stockResult + " Could not initialize the synthetic NOVR camera.");
            yield break;
        }

        var camera = new GameObject("Synthetic NOVR HUD camera", typeof(Camera)).GetComponent<Camera>();
        camera.CopyFrom(sceneCamera);
        camera.enabled = false;
        camera.stereoTargetEye = StereoTargetEyeMask.None;
        camera.targetTexture = null;
        camera.cullingMask = 1 << (int)LayerHelper.GetVrUiLayer();
        camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        camera.nearClipPlane = .01f;
        camera.farClipPlane = 10000;
        var viewProbe = new GameObject("Synthetic head view", typeof(Camera)).GetComponent<Camera>();
        viewProbe.CopyFrom(sceneCamera);
        viewProbe.enabled = false;
        viewProbe.transform.SetPositionAndRotation(sceneCamera.transform.position, sceneCamera.transform.rotation);
        viewProbe.ResetWorldToCameraMatrix();
        APIBus.SyntheticSceneCamera = viewProbe;
        APIBus.SyntheticHudCamera = camera;

        var harmony = new Harmony("novr.diagnostics.synthetic-hud");
        PatchLoader.ApplyForTypes(harmony, typeof(FlightHudPatch), typeof(HUDSightLayerPatch),
            typeof(HUDBoresightStatePatch), typeof(HUDBombingStatePatch));

        var stack = sceneCamera.GetUniversalAdditionalCameraData().cameraStack;
        var clippedCamera = new GameObject("Synthetic clipped HUD camera", typeof(Camera)).GetComponent<Camera>();
        clippedCamera.CopyFrom(camera);
        clippedCamera.transform.SetPositionAndRotation(camera.transform.position, camera.transform.rotation);
        clippedCamera.enabled = false;
        clippedCamera.cullingMask = 1 << (int)LayerHelper.GetVrUiClippedHudLayer();
        var cockpit = stack?.Find(item => item != null && item.name == NOUIManager.CockpitRendererCameraName);
        var profile = Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE");
        var native = profile == "mission-native";
        var emitCanvasGeometry = profile is "mission-canvas-emission" or "mission-canvas-style" or "mission-gear" or "mission-map" or
            "mission-novr-startup";
        var instrumentMeshProfile = profile == "mission-instruments-mesh";
        var meshExperiment = profile == "mission-sight-mesh" || instrumentMeshProfile;
        if (native)
        {
            if (stack == null)
            {
                Finish(false, stockResult + " The main camera renderer does not support camera stacking.");
                yield break;
            }
            camera.GetUniversalAdditionalCameraData().renderType = CameraRenderType.Overlay;
            camera.clearFlags = CameraClearFlags.Depth;
            camera.enabled = true;
            stack.Add(camera);
            var clippedData = clippedCamera.GetUniversalAdditionalCameraData();
            clippedData.renderType = CameraRenderType.Overlay;
            AccessTools.Field(typeof(UniversalAdditionalCameraData), "m_ClearDepth")?.SetValue(clippedData, false);
            clippedCamera.clearFlags = CameraClearFlags.Nothing;
            clippedCamera.enabled = true;
            var cockpitIndex = cockpit != null ? stack.IndexOf(cockpit) : -1;
            stack.Insert(cockpitIndex >= 0 ? cockpitIndex + 1 : stack.Count - 1, clippedCamera);
        }
        var seenCameras = new HashSet<string>();
        var enqueued = 0;
        var useMainAnchor = false;
        var renderEye = camera;
        var stages = new List<string>();
        void RecordStage(string stage) => stages.Add(stage);
        void DrawHud(ScriptableRenderContext context, Camera anchor)
        {
            var last = sceneCamera;
            if (!useMainAnchor && stack != null)
                foreach (var overlay in stack)
                    if (overlay != null && overlay.isActiveAndEnabled) last = overlay;
            seenCameras.Add($"{anchor.name} target={anchor.targetTexture?.name ?? "window"} expected={last.name}");
            if (native) return;
            var clippedAnchor = cockpit != null ? cockpit : last;
            var isHudAnchor = anchor == last;
            var isClippedAnchor = anchor == clippedAnchor;
            if (!isHudAnchor && !isClippedAnchor) return;
            if (emitCanvasGeometry)
            {
                if (isHudAnchor) ScriptableRenderContext.EmitGeometryForCamera(renderEye);
                if (isClippedAnchor) ScriptableRenderContext.EmitGeometryForCamera(clippedCamera);
            }
            if (meshExperiment && isHudAnchor)
            {
                Canvas.ForceUpdateCanvases();
                foreach (var experiment in flight.GetComponentsInChildren<SightMeshExperiment>())
                    experiment.PrepareForCamera();
            }
            enqueued++;
            HudLayerRendering.EnqueueDiagnosticPass(context, anchor, isHudAnchor ? renderEye : null, RecordStage,
                isClippedAnchor ? clippedCamera : null);
        }

        RenderPipelineManager.beginCameraRendering += DrawHud;
        try
        {
            mode.SetMode(HUDMode.LegacyCanvas);
            flight.gameObject.AddComponent<NOVRFlightHudBehavior>();
            if (emitCanvasGeometry && SceneSingleton<global::DynamicMap>.i is { } dynamicMap &&
                dynamicMap.maximizedMapCanvas != null)
                AttachMapBehaviors(dynamicMap, dynamicMap.maximizedMapCanvas, installMapBehavior: true);
            combat.ShowWeaponStation(gun);
            yield return null;
            yield return new WaitForEndOfFrame();

            if (profile == "mission-gear")
            {
                yield return CheckGearCycle(flight, camera);
                yield break;
            }

            if (profile == "mission-novr-startup")
            {
                yield return CaptureNovrStartup(flight);
                yield break;
            }

            if (profile == "mission-map")
            {
                var map = false;
                yield return CheckMapTransition(passed => map = passed, camera);
                Finish(map, stockResult + $" Map visibility, depth and transitions: {map}.");
                yield break;
            }

            if (profile == "mission-layout")
            {
                var docking = false;
                var map = false;
                yield return CheckDockingTransition(flight, camera, passed => docking = passed);
                yield return CheckMapTransition(passed => map = passed);
                Finish(docking && map, stockResult + $" Docking depth: {docking}. Map open and return: {map}.");
                yield break;
            }

            var state = AccessTools.Field(typeof(CombatHUD), "weaponState")?.GetValue(combat) as HUDBoresightState;
            var cue = state == null ? null :
                AccessTools.Field(typeof(HUDBoresightState), "boresight")?.GetValue(state) as Image;
            if (cue == null)
            {
                Finish(false, stockResult + " The synthetic NOVR run did not create a legacy gun sight.");
                yield break;
            }

            File.WriteAllText(Path.Combine(_output, "novr-gun-state.txt"),
                DescribeCue("Gun", cue, camera) +
                $"depth={Vector3.Distance(camera.transform.position, cue.transform.position):F1}");
            var shown = CaptureScreenPixels("novr-gun-visible");

            var experiment = SightMeshExperiment.FindFor(cue);
            if (experiment != null)
            {
                File.AppendAllText(Path.Combine(_output, "novr-gun-state.txt"), "\nMesh: " + experiment.RenderState);
                experiment.Suppressed = true;
            }
            cue.enabled = false;
            void HideCue() => cue.canvasRenderer.SetAlpha(0);
            Canvas.willRenderCanvases += HideCue;
            Color32[] hidden;
            try
            {
                yield return null;
                yield return new WaitForEndOfFrame();
                hidden = CaptureScreenPixels("novr-gun-hidden");
            }
            finally
            {
                Canvas.willRenderCanvases -= HideCue;
                cue.canvasRenderer.SetAlpha(1);
                if (experiment != null) experiment.Suppressed = false;
            }

            yield return null;
            yield return new WaitForEndOfFrame();
            var restored = CaptureScreenPixels("novr-gun-restored");
            var changed = CountCueDifference(shown, hidden, restored, Screen.width, Screen.height, bothSigns: meshExperiment);
            var depth = Vector3.Distance(camera.transform.position, cue.transform.position);
            var meshCount = 0;
            var faintMeshCount = 0;
            if (changed < 4)
            {
                Canvas.ForceUpdateCanvases();
                var mesh = cue.canvasRenderer.GetMesh();
                if (mesh != null && mesh.vertexCount != 0)
                {
                    var comparison = CreateMeshComparison(cue, mesh!);
                    yield return null;
                    yield return new WaitForEndOfFrame();
                    var meshShown = CaptureScreenPixels("novr-gun-mesh-visible");
                    comparison.SetActive(false);
                    yield return null;
                    yield return new WaitForEndOfFrame();
                    var meshHidden = CaptureScreenPixels("novr-gun-mesh-hidden");
                    comparison.SetActive(true);
                    yield return null;
                    yield return new WaitForEndOfFrame();
                    var meshRestored = CaptureScreenPixels("novr-gun-mesh-restored");
                    meshCount = CountCueDifference(meshShown, meshHidden, meshRestored, Screen.width, Screen.height);
                    faintMeshCount = CountCueDifference(meshShown, meshHidden, meshRestored, Screen.width, Screen.height, 1);
                    Destroy(comparison);
                }
            }

            // Render a known shader and geometry in the same culling layer.
            // Save both anchor samples to distinguish the final overlay path
            // from effects that hide all NOVR world-space UI.
            var control = GameObject.CreatePrimitive(PrimitiveType.Quad);
            control.layer = (int)LayerHelper.GetVrUiLayer();
            control.transform.SetPositionAndRotation(new Vector3(.75f, .4f, 3), Quaternion.identity);
            control.transform.localScale = Vector3.one * .35f;
            var controlMaterial = new Material(Shader.Find("Sprites/Default")) { color = Color.cyan };
            control.GetComponent<Renderer>().sharedMaterial = controlMaterial;
            yield return null;
            yield return new WaitForEndOfFrame();
            var finalAnchor = CaptureScreenPixels("novr-control-final-anchor");

            useMainAnchor = true;
            yield return null;
            yield return new WaitForEndOfFrame();
            var mainAnchor = CaptureScreenPixels("novr-control-main-anchor");
            control.SetActive(false);
            yield return null;
            yield return new WaitForEndOfFrame();
            var noControl = CaptureScreenPixels("novr-control-hidden");
            var finalControl = CountCyanDifference(finalAnchor, noControl);
            var mainControl = CountCyanDifference(mainAnchor, noControl);
            Destroy(control);
            Destroy(controlMaterial);
            useMainAnchor = false;
            var gunExcursion = default(CueExcursion);
            var gunRegion = new RectInt(Screen.width / 3, Screen.height / 3, Screen.width / 3, Screen.height / 3);
            yield return CheckCueExcursion(cue, "novr-gun", shown, hidden, restored, gunRegion, 24,
                result => gunExcursion = result);

            var bombsPassed = false;
            if (GameManager.GetLocalAircraft(out var aircraft) && aircraft != null)
                yield return CaptureNovrBomb(combat, aircraft, sceneCamera, camera, passed => bombsPassed = passed);

            var instrumentsPassed = true;
            var instrumentProfile = profile is "mission-hud" or "mission-canvas-emission" or "mission-canvas-style" || instrumentMeshProfile;
            if (instrumentProfile)
            {
                if (instrumentMeshProfile)
                    yield return CaptureInstrumentMeshes(flight, camera, clippedCamera, passed => instrumentsPassed = passed);
                else
                    yield return CaptureInstruments(flight, camera, passed => instrumentsPassed = passed,
                        compareMarkerStyle: profile == "mission-canvas-style");
                yield return CheckDockingTransition(flight, camera, passed => instrumentsPassed &= passed,
                    emitCanvasGeometry
                        ? tape => CaptureHeadFollowing(flight, tape, camera, clippedCamera, eye => renderEye = eye,
                            passed => instrumentsPassed &= passed)
                        : null);
                yield return CheckMapTransition(passed => instrumentsPassed &= passed, emitCanvasGeometry ? camera : null);
            }

            if (profile == "mission-mesh")
            {
                yield return CaptureMeshAudit(flight, camera, eye => renderEye = eye);
                yield return CheckMapTransition(passed => instrumentsPassed &= passed);
            }

            File.WriteAllText(Path.Combine(_output, "novr-render-cameras.txt"),
                $"Native overlay: {native}. Gun HUD passes enqueued: {enqueued}\n" + string.Join("\n", seenCameras) + "\n" + string.Join("\n", stages));
            Finish(changed >= 4 && Mathf.Abs(depth - 1000) < 1 && gunExcursion.Passed && stockBombPassed && bombsPassed && instrumentsPassed,
                stockResult + $" Synthetic NOVR ({(native ? "native overlay" : "HUD pass")}) gun visibility difference: {changed} pixels, depth {depth:F1}, same glyph as mesh: {meshCount} bright pixels ({faintMeshCount} at threshold 1). Mesh control on final/main anchor: {finalControl}/{mainControl} pixels. Gun look-away/return: {gunExcursion}. NOVR bomb pixels passed: {bombsPassed}. Instrument profile: {(instrumentProfile ? instrumentsPassed.ToString() : "not run")}.");

        }
        finally
        {
            RenderPipelineManager.beginCameraRendering -= DrawHud;
            if (native)
            {
                stack?.Remove(clippedCamera);
                stack?.Remove(camera);
            }
            harmony.UnpatchSelf();
            // Keep the cameras bound until shutdown because the converted
            // flight HUD can receive one last callback while Unity tears down.
        }
    }

    private IEnumerator CaptureNovrBomb(CombatHUD combat, Aircraft aircraft, Camera sceneCamera, Camera camera, Action<bool> complete)
    {
        complete(false);
        var output = Path.Combine(_output, "novr-bomb-state.txt");
        var station = aircraft.weaponStations.Find(candidate => candidate.WeaponInfo != null && candidate.WeaponInfo.bomb);
        var targets = AccessTools.Field(typeof(CombatHUD), "targetList")?.GetValue(combat) as List<Unit>;
        if (station == null || targets == null || _bombReference == null)
        {
            File.WriteAllText(output, "The stock baseline did not supply the bomb station and CCRP scene reference.");
            yield break;
        }

        var savedTargets = targets.ToArray();
        var timeScale = Time.timeScale;
        try
        {
            targets.Clear();
            combat.ShowWeaponStation(station);
            Time.timeScale = 1;
            yield return new WaitForSecondsRealtime(2);
            Time.timeScale = 0;
            APIBus.MainCamera.transform.SetPositionAndRotation(sceneCamera.transform.position, sceneCamera.transform.rotation);
            yield return null;
            yield return new WaitForEndOfFrame();
            var state = AccessTools.Field(typeof(CombatHUD), "weaponState")?.GetValue(combat) as HUDBombingState;
            var pipper = state == null ? null : AccessTools.Field(typeof(HUDBombingState), "ccipPipper")?.GetValue(state) as Image;
            var align = state == null ? null : AccessTools.Field(typeof(HUDBombingState), "alignmentBar")?.GetValue(state) as Image;

            File.WriteAllText(output, DescribeCue("CCIP", pipper, camera));
            var ccip = default(CueExcursion);
            // The gear-up straight flight fixture puts the impact point below
            // boresight. The selected building's release bar starts near boresight.
            yield return CaptureNovrBombCue(pipper, "novr-ccip", Rect.MinMaxRect(.35f, .04f, .65f, .4f),
                result => ccip = result);
            File.AppendAllText(output, $"CCIP look-away/return: {ccip}\n");

            targets.Add(_bombReference);
            yield return null;
            yield return new WaitForEndOfFrame();
            File.AppendAllText(output, DescribeCue("CCRP", align, camera));
            var ccrp = default(CueExcursion);
            yield return CaptureNovrBombCue(align, "novr-ccrp", Rect.MinMaxRect(.35f, .35f, .65f, .65f),
                result => ccrp = result);
            File.AppendAllText(output, $"CCRP look-away/return: {ccrp}\n");
            complete(ccip.Passed && ccrp.Passed);
        }
        finally
        {
            targets.Clear();
            targets.AddRange(savedTargets);
            Time.timeScale = timeScale;
        }
    }

    private IEnumerator CaptureNovrBombCue(Image? cue, string name, Rect expectedAnchor, Action<CueExcursion> complete)
    {
        complete(default);
        var visible = CaptureScreenPixels(name + "-visible");
        if (cue == null || !cue.isActiveAndEnabled) yield break;

        var experiment = SightMeshExperiment.FindFor(cue);
        if (experiment != null)
        {
            File.AppendAllText(Path.Combine(_output, "novr-bomb-state.txt"), $"{name} mesh: {experiment.RenderState}\n");
            experiment.Suppressed = true;
        }
        void HideCue() => cue.canvasRenderer.SetAlpha(0);
        Canvas.willRenderCanvases += HideCue;
        Color32[] hidden;
        try
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            hidden = CaptureScreenPixels(name + "-hidden");
        }
        finally
        {
            Canvas.willRenderCanvases -= HideCue;
            cue.canvasRenderer.SetAlpha(1);
            if (experiment != null) experiment.Suppressed = false;
        }
        yield return null;
        yield return new WaitForEndOfFrame();
        var restored = CaptureScreenPixels(name + "-restored");
        var inView = APIBus.CockpitHudCamera.WorldToViewportPoint(cue.transform.position);
        var placed = inView.z > 0 && expectedAnchor.Contains(inView);
        File.AppendAllText(Path.Combine(_output, "novr-bomb-state.txt"),
            $"{name} anchor {inView}: in expected fixture window {expectedAnchor}={placed}.\n");
        var x = Mathf.RoundToInt(inView.x * Screen.width);
        var y = Mathf.RoundToInt(inView.y * Screen.height);
        var region = new RectInt(x - Screen.width / 12, y - Screen.height / 6,
            Screen.width / 6, Screen.height / 3);
        yield return CheckCueExcursion(cue, name, visible, hidden, restored, region, 16, complete, placed);
    }

    private readonly struct CueExcursion
    {
        private readonly int reference;
        private readonly int absent;
        private readonly int returned;
        private readonly bool enabledAway;
        private readonly bool enabledBack;
        private readonly bool placed;

        internal CueExcursion(int reference, int absent, int returned, bool enabledAway, bool enabledBack, bool placed)
        {
            this.reference = reference;
            this.absent = absent;
            this.returned = returned;
            this.enabledAway = enabledAway;
            this.enabledBack = enabledBack;
            this.placed = placed;
        }

        internal bool Passed => reference >= 4 && absent * 4 >= reference * 3 &&
            returned * 4 >= reference * 3 && !enabledAway && enabledBack && placed;

        public override string ToString() =>
            $"{reference} reference px, {absent} absent, {returned} returned, " +
            $"enabled away/back {enabledAway}/{enabledBack}, placement={placed}";
    }

    private IEnumerator CheckCueExcursion(Image cue, string name, Color32[] visible, Color32[] hidden,
        Color32[] restored, RectInt region, int contrast, Action<CueExcursion> complete, bool placed = true)
    {
        var camera = APIBus.MainCamera.transform;
        var forward = camera.rotation;
        Color32[] away;
        bool enabledAway;
        try
        {
            camera.rotation = forward * Quaternion.Euler(0, 120, 0);
            yield return null;
            yield return new WaitForEndOfFrame();
            enabledAway = cue.isActiveAndEnabled;
            away = CaptureScreenPixels(name + "-look-away");
        }
        finally
        {
            camera.rotation = forward;
        }
        yield return null;
        yield return new WaitForEndOfFrame();
        var back = CaptureScreenPixels(name + "-look-back");
        var reference = 0;
        var absent = 0;
        var returned = 0;
        var width = Screen.width;
        var height = Screen.height;
        for (var y = Mathf.Max(0, region.yMin); y < Mathf.Min(height, region.yMax); y++)
        for (var x = Mathf.Max(0, region.xMin); x < Mathf.Min(width, region.xMax); x++)
        {
            var i = y * width + x;
            if (Difference(visible[i], hidden[i]) < contrast || Difference(restored[i], hidden[i]) < contrast ||
                Difference(visible[i], restored[i]) > 8) continue;

            reference++;
            if (Difference(away[i], hidden[i]) <= 8) absent++;
            if (Difference(back[i], restored[i]) <= 8) returned++;
        }
        complete(new CueExcursion(reference, absent, returned, enabledAway, cue.isActiveAndEnabled, placed));
    }

    private static string DescribeCue(string name, Image? cue, Camera camera)
        => cue == null ? $"{name} cue missing.\n" :
            $"{name} enabled={cue.isActiveAndEnabled}, culled={cue.canvasRenderer.cull}, " +
            $"viewport={camera.WorldToViewportPoint(cue.transform.position)}, rect={cue.rectTransform.rect}, " +
            $"world scale={cue.transform.lossyScale:F3}, color={cue.color}, material={cue.materialForRendering?.name}.\n";

    private Color32[] CaptureScreenPixels(string name)
    {
        var pixels = ScreenCapture.CaptureScreenshotAsTexture();
        File.WriteAllBytes(Path.Combine(_output, name + ".png"), pixels.EncodeToPNG());
        var colors = pixels.GetPixels32();
        Destroy(pixels);
        return colors;
    }

    private static int CountCyanDifference(Color32[] shown, Color32[] hidden)
    {
        var count = 0;
        for (var i = 0; i < shown.Length; i++)
        {
            if (shown[i].r < 32 && shown[i].g > 160 && shown[i].b > 160 &&
                shown[i].g - hidden[i].g > 24) count++;
        }

        return count;
    }

    private static int CountCueDifference(Color32[] shown, Color32[] hidden, Color32[] restored, int width, int height, int minimumDifference = 12, bool bothSigns = false)
    {
        var changed = 0;
        for (var y = height / 3; y < height * 2 / 3; y++)
        for (var x = width / 3; x < width * 2 / 3; x++)
        {
            var i = y * width + x;
            if (bothSigns ? Difference(shown[i], hidden[i]) >= minimumDifference * 2 &&
                Difference(restored[i], hidden[i]) >= minimumDifference * 2 && Difference(shown[i], restored[i]) <= 8 :
                shown[i].g - hidden[i].g >= minimumDifference && restored[i].g - hidden[i].g >= minimumDifference &&
                Mathf.Abs(shown[i].g - restored[i].g) <= 8) changed++;
        }
        return changed;
    }
}
