using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

// Opt-in entry point for the isolated player started by tools/HudCueChecks.
internal sealed partial class HudRenderTest : MonoBehaviour
{
    private string _output = null!;
    private int _renderFps = 1;
    private bool _benchmark;

    private void LateUpdate()
    {
        // Scene changes can restore the game's mixer settings.
        if (!_replaySound && AudioListener.volume != 0f) AudioListener.volume = 0f;
        // Throttle presentation without slowing fixed-step flight simulation.
        QualitySettings.vSyncCount = 0;
        if (_benchmark)
        {
            Application.targetFrameRate = -1;
            OnDemandRendering.renderFrameInterval = 1;
            return;
        }
        const int updateRate = 60;
        if (Application.targetFrameRate != updateRate)
            Application.targetFrameRate = updateRate;
        OnDemandRendering.renderFrameInterval = Mathf.Max(1, updateRate / _renderFps);
    }

    internal static bool TryStart()
    {
        var output = Environment.GetEnvironmentVariable("NOVR_HUD_RENDER_TEST");
        if (string.IsNullOrEmpty(output)) return false;
        var traceSound = Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") == "mission-perf" && Environment.GetEnvironmentVariable("NOVR_MUSIC_TRACE") == "1"
            && Environment.GetEnvironmentVariable("PULSE_SINK")?.StartsWith("novr_test_", StringComparison.Ordinal) == true;
        if (!traceSound) AudioListener.volume = 0f;
        var root = new GameObject("NOVR HUD render test");
        DontDestroyOnLoad(root);
        var test = root.AddComponent<HudRenderTest>();
        test._output = output;
        test._replaySound = traceSound;
        if (traceSound && !XrBenchmark) MusicProbe.AttachIfArmed(root);
        // The simulated OpenXR profile needs the complete production patch and loader path.
        return !XrBenchmark;
    }

    private IEnumerator Start()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("NOVR_HUD_TEST_FPS"), out var requestedFps))
            _renderFps = Mathf.Clamp(requestedFps, 1, 60);
        // The OpenXR player must keep calling xrWaitFrame throughout scene loading.
        if (XrBenchmark) _renderFps = 60;
        Directory.CreateDirectory(_output);
        File.WriteAllText(Path.Combine(_output, "started.txt"), $"{SystemInfo.graphicsDeviceType}, requested render cadence {_renderFps} FPS");
        var profile = Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE");
        if (profile is "mission-ui-load" or "mission-replay" or "mission" or "mission-stock" or "mission-ground" or "mission-native" or "mission-hud" or
            "mission-mesh" or "mission-layout" or "mission-sight-mesh" or "mission-instruments-mesh" or
            "mission-canvas-emission" or "mission-canvas-style" or "mission-gear" or "mission-map" or "mission-hud-startup" or
            "mission-novr-startup" or "mission-respawn" or "mission-perf")
        {
            yield return RunMission(airborne: !GroundBenchmark && profile is not ("mission-ground" or "mission-hud-startup" or "mission-novr-startup" or "mission-respawn"),
                captureStartup: profile == "mission-hud-startup");
            yield break;
        }
        // Let the player finish the preloader's initial scene load.
        yield return null;
        var load = SceneManager.LoadSceneAsync("GameWorld", LoadSceneMode.Additive);
        if (load == null)
        {
            Finish(false, "Could not load the installed GameWorld scene.");
            yield break;
        }
        yield return load;

        var scene = SceneManager.GetSceneByName("GameWorld");
        CombatHUD? source = null;
        foreach (var root in scene.GetRootGameObjects())
        {
            source = root.GetComponentInChildren<CombatHUD>(true);
            if (source != null) break;
        }
        if (source == null)
        {
            Finish(false, "CombatHUD is missing from GameWorld.");
            yield break;
        }

        var prefab = AccessTools.Field(typeof(CombatHUD), "BoresightUI")?.GetValue(source) as GameObject;
        var bombPrefab = AccessTools.Field(typeof(CombatHUD), "BombingUI")?.GetValue(source) as GameObject;
        if (prefab == null || bombPrefab == null)
        {
            Finish(false, "The installed CombatHUD did not expose both sight prefabs.");
            yield break;
        }

        // The menu remains loaded alongside GameWorld and otherwise covers
        // the fixture on the backbuffer with its overlay canvas.
        var fixtureScene = SceneManager.CreateScene("NOVR HUD fixture");
        SceneManager.SetActiveScene(fixtureScene);
        for (var index = 0; index < SceneManager.sceneCount; index++)
        {
            var loadedScene = SceneManager.GetSceneAt(index);
            if (!loadedScene.isLoaded || loadedScene == fixtureScene) continue;
            foreach (var root in loadedScene.GetRootGameObjects())
                root.SetActive(false);
        }
        foreach (var camera in FindObjectsByType<Camera>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            camera.enabled = false;
        foreach (var overlay in FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            overlay.enabled = false;

        var pass = new GameObject("Sight fixture camera", typeof(Camera)).GetComponent<Camera>();
        pass.clearFlags = CameraClearFlags.SolidColor;
        pass.backgroundColor = new Color(.12f, 0, .12f, 1);
        pass.enabled = true;
        pass.cullingMask = 0;
        pass.nearClipPlane = .1f;
        pass.farClipPlane = 1500;
        pass.fieldOfView = 52;
        var target = new RenderTexture(640, 480, 24);
        target.Create();
        pass.targetTexture = target;

        var hudCamera = new GameObject("NOVR fixture HUD camera", typeof(Camera)).GetComponent<Camera>();
        hudCamera.CopyFrom(pass);
        hudCamera.targetTexture = null;
        hudCamera.enabled = false;
        hudCamera.cullingMask = 1 << (int)LayerHelper.GetVrUiLayer();

        var hud = new GameObject("Sight fixture canvas", typeof(RectTransform), typeof(Canvas));
        hud.SetActive(false);
        var canvasRect = hud.GetComponent<RectTransform>();
        canvasRect.sizeDelta = new Vector2(1600, 1200);
        canvasRect.position = Vector3.forward * VrUi.HarmonyPatches.HudCueProjection.Radius;
        var canvas = hud.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = hudCamera;
        var aircraftHud = new GameObject("HUDCenter").transform;
        aircraftHud.SetParent(hud.transform, false);
        var instance = Instantiate(prefab, aircraftHud);
        foreach (var component in instance.GetComponentsInChildren<HUDWeaponState>(true))
            component.enabled = false;
        var state = instance.GetComponent<HUDBoresightState>();
        var cross = state == null ? null : AccessTools.Field(typeof(HUDBoresightState), "boresight")?.GetValue(state) as Image;
        if (cross == null)
        {
            Finish(false, "The installed boresight prefab has no cross image.");
            yield break;
        }
        foreach (var graphic in instance.GetComponentsInChildren<Graphic>(true))
            graphic.enabled = graphic == cross;

        LayerHelper.SetLayerRecursive(hud.transform, LayerHelper.GetVrUiLayer());
        if (!VrUi.HarmonyPatches.HudCueProjection.TryProject(Vector3.forward, pass.transform.position,
            pass.transform.rotation, out var position))
        {
            Finish(false, "NOVR rejected a cue straight ahead.");
            yield break;
        }
        // Replay the stock desktop reset immediately before projecting, then
        // apply the same late placement the game applies before rendering.
        aircraftHud.position = Vector3.zero;
        VrUi.SpecialBehavior.NOVRFlightHudBehavior.PlaceAircraftHud(hud.transform, aircraftHud, pass.transform.position);
        cross.transform.SetPositionAndRotation(position, pass.transform.rotation);
        VrUi.SpecialBehavior.NOVRFlightHudBehavior.PlaceAircraftHud(hud.transform, aircraftHud, pass.transform.position);
        if (Vector3.Distance(cross.transform.position, position) > .01f)
        {
            Finish(false, "A late HUD parent update moved the projected sight.");
            yield break;
        }
        File.WriteAllText(Path.Combine(_output, "anchor-regression.txt"),
            $"Projected depth {pass.WorldToViewportPoint(cross.transform.position).z:F2} after the late HUD parent update.");
        var control = new GameObject("Positive control", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        control.transform.SetParent(hud.transform, false);
        control.gameObject.layer = (int)LayerHelper.GetVrUiLayer();
        control.color = Color.cyan;
        control.rectTransform.sizeDelta = new Vector2(120, 120);
        control.transform.position = new Vector3(-250, 0, 1000);
        var meshControl = GameObject.CreatePrimitive(PrimitiveType.Quad);
        meshControl.layer = (int)LayerHelper.GetVrUiLayer();
        meshControl.transform.position = new Vector3(.75f, 0, 3);
        meshControl.transform.localScale = Vector3.one * .4f;
        var shader = Shader.Find("Sprites/Default");
        if (shader != null)
            meshControl.GetComponent<Renderer>().sharedMaterial = new Material(shader) { color = Color.white };

        hud.SetActive(true);
        var rendered = 0;
        var emitCanvasGeometry = false;
        Camera? clippedFixtureCamera = null;
        void OnRendered(ScriptableRenderContext context, Camera camera)
        {
            if (camera == pass) rendered++;
        }
        void OnRender(ScriptableRenderContext context, Camera camera)
        {
            if (camera != pass) return;
            if (emitCanvasGeometry)
            {
                ScriptableRenderContext.EmitGeometryForCamera(hudCamera);
                if (clippedFixtureCamera != null)
                    ScriptableRenderContext.EmitGeometryForCamera(clippedFixtureCamera);
            }
            VrUi.HudLayerRendering.EnqueueDiagnosticPass(context, pass, hudCamera, clippedCamera: clippedFixtureCamera);
        }

        IEnumerator RenderOffscreen()
        {
            rendered = 0;
            Canvas.ForceUpdateCanvases();
            RenderPipelineManager.beginCameraRendering += OnRender;
            RenderPipelineManager.endCameraRendering += OnRendered;
            try
            {
                var deadline = Time.unscaledTime + 8;
                while (rendered < 2 && Time.unscaledTime < deadline)
                    yield return null;
            }
            finally
            {
                RenderPipelineManager.beginCameraRendering -= OnRender;
                RenderPipelineManager.endCameraRendering -= OnRendered;
            }
        }

        yield return RenderOffscreen();
        if (rendered == 0)
        {
            Finish(false, "URP did not finish a frame for the fixture camera.");
            yield break;
        }

        var controlMesh = control.canvasRenderer.GetMesh();
        var cueMesh = cross.canvasRenderer.GetMesh();
        File.WriteAllText(Path.Combine(_output, "fixture.txt"),
            $"prefabActive={instance.activeSelf} crossActive={cross.isActiveAndEnabled} " +
            $"color={cross.color} sprite={cross.sprite?.name} shader={cross.material.shader.name} " +
            $"cull={cross.canvasRenderer.cull} scale={cross.transform.lossyScale} " +
            $"size={cross.rectTransform.rect} viewport={pass.WorldToViewportPoint(cross.transform.position)} " +
            $"controlCull={control.canvasRenderer.cull} controlAlpha={control.canvasRenderer.GetInheritedAlpha()} " +
            $"controlVertices={controlMesh?.vertexCount} cueVertices={cueMesh?.vertexCount} " +
            $"meshShader={shader?.name} supported={shader?.isSupported}");

        var canvasCapture = Capture(target, "gun-center");
        emitCanvasGeometry = true;
        if (profile == "fixture-stereo")
        {
            control.enabled = false;
            meshControl.SetActive(false);
            yield return CheckCanvasStereo(hudCamera, pass, target, cross, RenderOffscreen,
                camera => clippedFixtureCamera = camera);
            yield break;
        }
        yield return RenderOffscreen();
        emitCanvasGeometry = false;
        var emitCapture = Capture(target, "gun-center-emitted-geometry");
        File.WriteAllText(Path.Combine(_output, "canvas-emission.txt"),
            $"Baseline cue/control/mesh: {canvasCapture.Cue}/{canvasCapture.Control}/{canvasCapture.Mesh}. " +
            $"After EmitGeometryForCamera: {emitCapture.Cue}/{emitCapture.Control}/{emitCapture.Mesh}.");
        // Compare the same canvas against a native base camera on the
        // private display. This removes both the texture target and HUD pass.
        pass.targetTexture = null;
        pass.cullingMask = hudCamera.cullingMask;
        canvas.worldCamera = pass;
        yield return null;
        yield return new WaitForEndOfFrame();
        var windowFrame = ScreenCapture.CaptureScreenshotAsTexture();
        var windowCapture = SaveAndCount(windowFrame, "gun-window-native");
        var overlayCanvas = new GameObject("Screen-space render control", typeof(RectTransform), typeof(Canvas))
            .GetComponent<Canvas>();
        overlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        var overlayControl = new GameObject("Screen-space cyan", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        overlayControl.transform.SetParent(overlayCanvas.transform, false);
        overlayControl.rectTransform.anchoredPosition = new Vector2(-125, 0);
        overlayControl.rectTransform.sizeDelta = new Vector2(64, 64);
        overlayControl.color = Color.cyan;
        Canvas.ForceUpdateCanvases();
        yield return null;
        yield return new WaitForEndOfFrame();
        var overlayCapture = SaveAndCount(ScreenCapture.CaptureScreenshotAsTexture(), "screen-overlay-control");
        overlayCanvas.gameObject.SetActive(false);
        Destroy(overlayCanvas.gameObject);
        pass.cullingMask = 0;
        canvas.worldCamera = hudCamera;

        RenderPipelineManager.beginCameraRendering += OnRender;
        yield return null;
        yield return new WaitForEndOfFrame();
        RenderPipelineManager.beginCameraRendering -= OnRender;
        var windowHudCapture = SaveAndCount(ScreenCapture.CaptureScreenshotAsTexture(), "gun-window-hud-pass");
        pass.targetTexture = target;

        // Diagnostic comparison using the exact mesh produced by the game's
        // Image. Keep the original CanvasRenderer capture as the fixture result.
        var meshCue = CreateMeshComparison(cross, cueMesh!);
        cross.enabled = false;

        yield return RenderOffscreen();
        var meshCapture = Capture(target, "gun-canvas-mesh");

        // Translate along identical view rays and preserve angular dimensions
        // to isolate whether the failure depends on the 1,000 unit HUD radius.
        meshCue.SetActive(false);
        cross.enabled = true;
        cross.transform.position *= .004f;
        cross.transform.localScale *= .004f;
        control.transform.position *= .004f;
        control.transform.localScale *= .004f;
        var farControl = Instantiate(meshControl);
        farControl.transform.position = new Vector3(250, 165, 1000);
        farControl.transform.localScale = Vector3.one * 100;
        Canvas.ForceUpdateCanvases();
        yield return RenderOffscreen();
        var nearCapture = Capture(target, "gun-near-canvas");

        hud.SetActive(false);
        farControl.SetActive(false);
        var bombing = Instantiate(bombPrefab, hud.transform);
        foreach (var component in bombing.GetComponentsInChildren<HUDWeaponState>(true))
            component.enabled = false;
        LayerHelper.SetLayerRecursive(bombing.transform, LayerHelper.GetVrUiLayer());
        var bombState = bombing.GetComponent<HUDBombingState>();
        int ccipPixels = 0, ccrpPixels = 0;
        foreach (var (mode, field) in new[] { ("ccip", "ccipPipper"), ("ccrp", "alignmentBar") })
        {
            var sourceImage = bombState == null ? null :
                AccessTools.Field(typeof(HUDBombingState), field)?.GetValue(bombState) as Image;
            if (sourceImage == null) continue;
            foreach (var graphic in hud.GetComponentsInChildren<Graphic>(true))
                graphic.enabled = graphic == sourceImage;
            // Stock holds the CCRP subtree inactive before its display state is selected.
            for (var node = sourceImage.transform; node != null && node != hud.transform; node = node.parent)
                node.gameObject.SetActive(true);
            sourceImage.transform.SetPositionAndRotation(position, pass.transform.rotation);
            hud.SetActive(true);
            Canvas.ForceUpdateCanvases();
            yield return null;
            var generatedMesh = sourceImage.canvasRenderer.GetMesh();
            if (generatedMesh == null || generatedMesh.vertexCount == 0)
            {
                hud.SetActive(false);
                continue;
            }
            var visual = CreateMeshComparison(sourceImage, generatedMesh!);
            hud.SetActive(false);

            yield return RenderOffscreen();
            var capture = Capture(target, mode + "-canvas-mesh");
            if (mode == "ccip") ccipPixels = capture.Cue;
            else ccrpPixels = capture.Cue;
            Destroy(visual);
        }

        Finish(canvasCapture.Cue >= 4 && canvasCapture.Control >= 4 && ccipPixels >= 4 && ccrpPixels >= 4,
            $"Texture canvas cue/control: {canvasCapture.Cue}/{canvasCapture.Control}, " +
            $"window native cue/control: {windowCapture.Cue}/{windowCapture.Control}, " +
            $"screen overlay control: {overlayCapture.Control}, " +
            $"window HUD pass cue/control: {windowHudCapture.Cue}/{windowHudCapture.Control}, " +
            $"independent mesh control: {canvasCapture.Mesh}, same gun cue as mesh: {meshCapture.Cue}, " +
            $"near canvas: {nearCapture.Cue}, near control: {nearCapture.Control}, both mesh controls: {nearCapture.Mesh}, " +
            $"CCIP cue as mesh: {ccipPixels}, CCRP cue as mesh: {ccrpPixels}.");
    }

    private static GameObject CreateMeshComparison(Graphic image, Mesh generatedMesh)
    {
        var fixture = new GameObject("Canvas mesh comparison", typeof(MeshFilter), typeof(MeshRenderer));
        fixture.layer = image.gameObject.layer;
        fixture.transform.SetPositionAndRotation(image.transform.position, image.transform.rotation);
        fixture.transform.localScale = image.transform.lossyScale;
        fixture.GetComponent<MeshFilter>().sharedMesh = Instantiate(generatedMesh);
        var renderer = fixture.GetComponent<MeshRenderer>();
        renderer.sharedMaterial = image.materialForRendering;
        var textureBinding = new MaterialPropertyBlock();
        textureBinding.SetTexture("_MainTex", image.mainTexture);
        renderer.SetPropertyBlock(textureBinding);
        return fixture;
    }

    private (int Cue, int Control, int Mesh) Capture(RenderTexture target, string name)
        => SaveAndCount(ReadTarget(target), name);

    private static Texture2D ReadTarget(RenderTexture target)
    {
        var active = RenderTexture.active;
        RenderTexture.active = target;
        var pixels = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        pixels.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
        pixels.Apply();
        RenderTexture.active = active;
        return pixels;
    }

    private (int Cue, int Control, int Mesh) SaveAndCount(Texture2D pixels, string name)
    {
        File.WriteAllBytes(Path.Combine(_output, name + ".png"), pixels.EncodeToPNG());
        var cue = 0;
        var control = 0;
        var mesh = 0;
        var colors = pixels.GetPixels32();
        var width = pixels.width;
        var height = pixels.height;
        Destroy(pixels);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var pixel = colors[y * width + x];
            // Isolate the green cue, cyan control and white mesh against the
            // magenta clear. Neutral or tinted background pixels do not pass.
            if (pixel.g <= 24) continue;
            if (x * 640 < 260 * width) control++;
            else if (x * 640 <= 380 * width) cue++;
            else mesh++;
        }

        return (cue, control, mesh);
    }

    private void Finish(bool passed, string result)
    {
        File.WriteAllText(Path.Combine(_output, "result.txt"), result);
        Application.Quit(passed ? 0 : 1);
    }
}
