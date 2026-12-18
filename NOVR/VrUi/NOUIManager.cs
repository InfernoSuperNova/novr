using System;
using System.Reflection;
using HarmonyLib;
using NOVR.VrCamera;
using NOVR.VrUi.Native;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace NOVR.VrUi;

public class NOUIManager : NOVRBehaviour
{
    private const float SmoothingFactor = 10f;
    // The game's overlay camera that renders cockpit interior geometry (layers Cockpit and
    // CockpitAndExternal). The clipped HUD camera must render right after it, because the
    // next camera in the stack (postProcessingRenderer) clears the depth buffer.
    internal const string CockpitRendererCameraName = "cockpitRenderer";
    private static readonly FieldInfo? ClearDepthField = AccessTools.Field(typeof(UniversalAdditionalCameraData), "m_ClearDepth");
    private Camera? _cockpitHudCamera;
    private Camera? _clippedHudCamera;
    private GameObject? _smoothedForwardReference;
    private Camera? _cachedMainCamera;
    private UniversalAdditionalCameraData? _cachedMainCameraData;
    private bool _lastHudPassActive;
    private bool _lastXrEnabled;
    private int _lastStackCount = -1;
    private bool _uiCamerasConfigured;

    public static NOUIManager I { get; private set; }

    public Camera CockpitHudCamera => _cockpitHudCamera ??= CreateUiCamera("VrCockpitHudCamera", 100, LayerHelper.GetVrUiLayer());
    public Camera ClippedHudCamera => _clippedHudCamera ??= CreateClippedHudCamera();
    public GameObject CockpitHudReference => _smoothedForwardReference ??= CreateSmoothedForwardReference();

    private GameObject CreateSmoothedForwardReference()
    {
        var go = new GameObject("SmoothedForwardReference");
        go.transform.SetParent(transform);
        
        var cam = CockpitHudCamera;
        go.transform.position = cam.transform.position;
        go.transform.localRotation = cam.transform.localRotation;
        return go;
    }

    private new void Awake()
    {
        base.Awake();
        APIBus.OnMainCameraChanged += OnMainCameraChanged;
    }

    private void OnDestroy()
    {
        APIBus.OnMainCameraChanged -= OnMainCameraChanged;
    }

    private void Start()
    {
        I = this;
        if (NOVRPlugin.LogSource != null)
            NOVRPlugin.LogSource.LogMessage($"[NOUIManager] Start called, creating children. parent={(transform.parent != null ? transform.parent.name : "<none>")}");
        Create<UIBehaviorPatcher>(transform);
        UIBehaviorPatcher.DoPatching();
        Create<VrUiCursor>(transform);
        HudLayerRendering.Install();
        Create<VrControllerLaser>(transform);
        Create<NativeVrUiRoot>(transform);
        ConfigureUiCameras();
    }

    protected override void OnSettingChanged()
    {
        base.OnSettingChanged();
        ConfigureUiCameras();
    }

    private void Update()
    {
        SyncUiCamerasIfNeeded();
        UpdateSmoothedPosition();
    }

    private void UpdateSmoothedPosition()
    {
        var smoothedForwardReference = CockpitHudReference;
        var cam = CockpitHudCamera;
        smoothedForwardReference.transform.position = cam.transform.position;
        smoothedForwardReference.transform.localRotation = Quaternion.Lerp(smoothedForwardReference.transform.localRotation, cam.transform.localRotation, Mathf.Clamp(Time.deltaTime * SmoothingFactor, 0, 1));
    }

    

    private Camera CreateUiCamera(string cameraName, float depth, LayerHelper.Layers layer)
    {
        var poseDriver = Create<NOVRPoseDriver>(transform);
        poseDriver.name = cameraName;

        var camera = poseDriver.gameObject.AddComponent<Camera>();
        var additionalCameraData = poseDriver.gameObject.AddComponent<UniversalAdditionalCameraData>();
        VrCameraManager.IgnoredCameras.Add(camera);

        camera.stereoTargetEye = StereoTargetEyeMask.Both;
        camera.targetTexture = null;
        camera.clearFlags = CameraClearFlags.Depth;
        camera.backgroundColor = Color.clear;
        camera.depth = depth;
        camera.allowHDR = false;
        camera.allowMSAA = false;
        camera.cullingMask = 1 << (int)layer;
        additionalCameraData.renderType = CameraRenderType.Overlay;

        return camera;
    }

    private Camera CreateClippedHudCamera()
    {
        var camera = CreateUiCamera("VrClippedHudCamera", 99, LayerHelper.GetVrUiClippedHudLayer());

        // Keep the depth buffer written by cockpitRenderer so HUD elements on the clipped
        // layer are occluded by opaque cockpit geometry (instrument panel, canopy frame).
        // URP exposes clearDepth as get-only, so the serialized field is set via reflection.
        if (ClearDepthField != null)
        {
            ClearDepthField.SetValue(camera.GetComponent<UniversalAdditionalCameraData>(), false);
        }
        else
        {
            Debug.LogWarning($"{nameof(NOUIManager)}: UniversalAdditionalCameraData.m_ClearDepth not found; cockpit geometry will not occlude the clipped HUD layer");
        }

        camera.clearFlags = CameraClearFlags.Nothing;
        return camera;
    }

    private void OnMainCameraChanged(Camera? previous, Camera? newCam)
    {
        _cachedMainCamera = newCam;
        _cachedMainCameraData = newCam != null ? newCam.gameObject.GetComponent<UniversalAdditionalCameraData>() : null;
        _lastStackCount = -1;

        var cameraStack = _cachedMainCameraData?.cameraStack;
        if (cameraStack == null)
        {
            return;
        }

        SyncCameraStack(cameraStack);
    }

    private System.Collections.Generic.List<Camera>? GetCachedMainCameraStack()
    {
        var mainCamera = APIBus.MainCamera;
        if (mainCamera == null)
        {
            _cachedMainCamera = null;
            _cachedMainCameraData = null;
            return null;
        }

        if (_cachedMainCamera != mainCamera)
        {
            _cachedMainCamera = mainCamera;
            _cachedMainCameraData = mainCamera.GetComponent<UniversalAdditionalCameraData>();
            _lastStackCount = -1;
        }

        return _cachedMainCameraData != null ? _cachedMainCameraData.cameraStack : null;
    }

    private void SyncUiCamerasIfNeeded()
    {
        if (!_uiCamerasConfigured)
        {
            ConfigureUiCameras();
            return;
        }

        var xrEnabled = XRSettings.enabled;
        if (xrEnabled != _lastXrEnabled)
        {
            _lastXrEnabled = xrEnabled;
            ConfigureUiCamera(CockpitHudCamera);
        }

        var cameraStack = GetCachedMainCameraStack();
        if (cameraStack == null) return;

        var hudPassActive = HudLayerRendering.Active;
        if (hudPassActive == _lastHudPassActive && cameraStack.Count == _lastStackCount)
        {
            return;
        }

        SyncCameraStack(cameraStack);
    }

    private void SyncCameraStack(System.Collections.Generic.List<Camera> cameraStack)
    {
        var hudPassActive = HudLayerRendering.Active;
        SyncStackMembership(cameraStack);
        if (!hudPassActive)
        {
            EnforceClippedCameraStackPosition(cameraStack);
        }

        _lastHudPassActive = hudPassActive;
        _lastStackCount = cameraStack.Count;
    }

    // Overlay cameras render as part of the main camera's stack. With HudLayerRendering active they
    // are kept out of it (URP never renders an overlay camera outside a stack, so they cost nothing)
    // and the pass draws their layers; they stay enabled for pose, planes, culling and pointer rays.
    private void SyncStackMembership(System.Collections.Generic.List<Camera> cameraStack)
    {
        if (HudLayerRendering.Active)
        {
            cameraStack.Remove(ClippedHudCamera);
            cameraStack.Remove(CockpitHudCamera);
            return;
        }

        // Append only; EnforceClippedCameraStackPosition orders the stack when membership changes.
        if (!cameraStack.Contains(ClippedHudCamera))
        {
            cameraStack.Add(ClippedHudCamera);
        }

        if (!cameraStack.Contains(CockpitHudCamera))
        {
            cameraStack.Add(CockpitHudCamera);
        }
    }

    private void ConfigureUiCameras()
    {
        _lastXrEnabled = XRSettings.enabled;
        ConfigureUiCamera(CockpitHudCamera);
        ConfigureClippedHudCamera(ClippedHudCamera);
        _uiCamerasConfigured = true;

        var cameraStack = GetCachedMainCameraStack();
        if (cameraStack != null)
        {
            SyncCameraStack(cameraStack);
        }
    }

    // The clipped HUD camera must render directly after the game's cockpitRenderer to see
    // its depth buffer, but the game adds its overlay cameras to the stack at its own pace,
    // so the position is re-checked whenever the stack changes.
    private void EnforceClippedCameraStackPosition(System.Collections.Generic.List<Camera> cameraStack)
    {
        var clippedHudCamera = ClippedHudCamera;
        var currentIndex = cameraStack.IndexOf(clippedHudCamera);
        if (currentIndex < 0) return;

        var desiredIndex = -1;
        for (var i = 0; i < cameraStack.Count; i++)
        {
            var stackCamera = cameraStack[i];
            if (stackCamera != null && stackCamera.name == CockpitRendererCameraName)
            {
                desiredIndex = i + 1;
                break;
            }
        }

        if (desiredIndex < 0)
        {
            // No cockpit renderer (e.g. menus): keep it just before the main HUD camera.
            var hudIndex = cameraStack.IndexOf(CockpitHudCamera);
            desiredIndex = hudIndex >= 0 ? hudIndex : cameraStack.Count;
        }

        if (desiredIndex > currentIndex) desiredIndex--;
        if (desiredIndex == currentIndex) return;

        cameraStack.RemoveAt(currentIndex);
        cameraStack.Insert(desiredIndex, clippedHudCamera);
        Debug.Log($"{nameof(NOUIManager)}: moved clipped HUD camera in stack from {currentIndex} to {desiredIndex}");
    }

    private static void ConfigureUiCamera(Camera camera)
    {
        camera.clearFlags = CameraClearFlags.Depth;
        camera.backgroundColor = Color.clear;
        camera.targetTexture = null;
        camera.nearClipPlane = 0.01f;
        camera.farClipPlane = 10000f;
        camera.rect = new Rect(0f, 0f, 1f, 1f);
        // Wide symmetric mono projection for WorldToScreenPoint / GraphicRaycaster viewport checks.
        // Setting projectionMatrix directly bypasses CameraPatch (which blocks set_fieldOfView) and
        // ensures right/left-edge VR panels (~39° off-center) never clip against the narrow 60° mono
        // frustum (~27° half-angle at 0.9 XR eye aspect) when HudLayerRendering keeps this camera
        // out of URP's cameraStack. OpenXR stereo rendering uses XRPass matrices and ignores this.
        // Only apply while XR is active so flatscreen fallback keeps the standard projection.
        if (XRSettings.enabled)
        {
            var aspect = camera.pixelHeight > 0 ? Mathf.Max(1.0f, (float)camera.pixelWidth / camera.pixelHeight) : 1.0f;
            camera.projectionMatrix = Matrix4x4.Perspective(120f, aspect, camera.nearClipPlane, camera.farClipPlane);
        }
        else
        {
            camera.ResetProjectionMatrix();
        }
    }

    private static void ConfigureClippedHudCamera(Camera camera)
    {
        camera.clearFlags = CameraClearFlags.Nothing;
        camera.backgroundColor = Color.clear;
        camera.targetTexture = null;
        camera.rect = new Rect(0f, 0f, 1f, 1f);

        // This camera depth-tests against cockpitRenderer's buffer (near 0.01, far 5).
        // The projections don't need to match: the pitch ladder sits at ~1000m, and with
        // near=0.01 its depth value lands below any cockpit geometry inside 5m while still
        // beating the cleared far-plane value, so cockpit occludes it and sky doesn't.
        // The far plane just has to contain the 1000m slices.
        camera.nearClipPlane = 0.01f;
        camera.farClipPlane = 10000f;
    }
}
