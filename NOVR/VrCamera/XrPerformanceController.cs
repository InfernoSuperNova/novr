using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

/// <summary>
/// Applies Unity 6.3 URP and cockpit MFD performance optimizations:
/// limits video to 30 Hz with stall recovery, keeps the map at 20 Hz,
/// and applies URP render scale from <see cref="ModConfiguration"/>.
/// </summary>
public sealed class XrPerformanceController : MonoBehaviour
{
    private enum CameraRole : byte
    {
        None,
        TargetCam,
        TargetCamUi,
        TacScreen,
    }

    private readonly DisplayCadence _video = new();
    private readonly DisplayCadence _map = new();
    private const int MaxCachedCameraRoles = 128;

    private static XrPerformanceController? _instance;

    private UniversalRenderPipelineAsset? _appliedUrpAsset;
    private float _defaultRenderScale = 1.0f;

    private readonly Dictionary<int, CameraRole> _cameraRoles = new();
    private readonly Dictionary<Camera, (UniversalAdditionalCameraData? uacd, bool renderShadows, bool allowMsaa)> _targetCameraDefaults = new();
    private readonly List<Camera> _staleTargetCameras = new();

    private void OnEnable()
    {
        _instance = this;
        QualitySettings.activeQualityLevelChanged += HandleQualityLevelChanged;
        SubscribeConfigEvents();
        ApplyUrpSettings(logSummary: true);
    }

    private void OnDisable()
    {
        if (_instance == this)
            _instance = null;
        QualitySettings.activeQualityLevelChanged -= HandleQualityLevelChanged;
        RestoreUrpAssetDefaults();
        RestoreAllTargetCameras();
        _profile = null;
        _cameraRoles.Clear();
        UnsubscribeConfigEvents();
    }

    // Filter MFD cameras BEFORE UniversalRenderPipeline.Render captures `int count = cameras.Count;`.
    // Mutating `cameras` inside RenderPipelineManager.beginContextRendering shrinks the list after
    // `count` is captured, throwing ArgumentOutOfRangeException and skipping RenderGraph.EndFrame().
    [HarmonyPatch(typeof(UniversalRenderPipeline), "Render", typeof(ScriptableRenderContext), typeof(List<Camera>))]
    private static class UniversalRenderPipelineRenderPatch
    {
        [HarmonyPrefix]
        private static void Prefix(List<Camera> cameras)
        {
            _instance?.FilterAndOptimizeCameras(cameras);
        }
    }

    // The stock canopy_int material is on Cockpit (layer 3). CameraStateManager
    // requests a fresh color texture for it after cockpit opaques. The earlier
    // inherited world copy is unused. Only change this view's transient request,
    // leaving explicit camera and ScriptableRenderPass color requests intact.
    [HarmonyPatch(typeof(UniversalRenderPipeline), "InitializeAdditionalCameraData")]
    private static class WorldColorCopyPatch
    {
        private static void Postfix(Camera __0, UniversalAdditionalCameraData __1, UniversalCameraData __4)
        {
            const int cockpitLayer = 1 << 3;
            if (!__4.requiresOpaqueTexture || __4.renderType != CameraRenderType.Base ||
                !__4.xr.enabled || __1 == null || __1.requiresColorOption != CameraOverrideOption.UsePipelineSettings ||
                __0 != APIBus.MainCamera || __0.targetTexture != null || (__0.cullingMask & cockpitLayer) != 0 ||
                CameraStateManager.cameraMode != CameraMode.cockpit ||
                ModConfiguration.Instance?.SkipWorldColorCopy.Value != true) return;

            var manager = SceneSingleton<CameraStateManager>.i;
            var cockpit = manager != null ? manager.cockpitCamRender : null;
            if (cockpit != null && cockpit.isActiveAndEnabled && (cockpit.cullingMask & cockpitLayer) != 0 &&
                __1.cameraStack?.Contains(cockpit) == true)
                __4.requiresOpaqueTexture = false;
        }
    }

    internal static void RegisterDisplayCamera(Camera camera, bool overlay)
    {
        if (_instance == null) return;
        _instance._cameraRoles[camera.GetInstanceID()] = overlay ? CameraRole.TargetCamUi : CameraRole.TargetCam;
    }

    // unscaledDeltaTime describes the previous frame. Group by the previous
    // render decision to compare frame pacing with and without the video pass.
    private Diagnostics.CockpitFrameProfile? _profile;
    internal static Diagnostics.CockpitFrameProfile? ActiveProfile => _instance?._profile;
    private int _frame = -1;
    private bool _videoScheduled;
    private float _videoTime, _otherTime;
    private int _videoFrames, _otherFrames;

    private void RecordFrame(bool scheduleVideo)
    {
        var frame = Time.frameCount;
        if (frame == _frame)
        {
            _videoScheduled |= scheduleVideo;
            return;
        }
        if (ModConfiguration.Instance?.FrameProfiling.Value != true)
            _profile = null;
        else if (_profile == null || frame != _frame + 1)
            _profile = new Diagnostics.CockpitFrameProfile();
        else
            _profile.FinishFrame(_frame, Time.unscaledDeltaTime * 1000.0);
        if (frame == _frame + 1)
        {
            if (_videoScheduled)
            {
                _videoTime += Time.unscaledDeltaTime;
                _videoFrames++;
            }
            else
            {
                _otherTime += Time.unscaledDeltaTime;
                _otherFrames++;
            }
        }
        _frame = frame;
        _videoScheduled = scheduleVideo;
        if (_videoTime + _otherTime < 5f) return;
        if (_videoFrames > 0)
            Debug.Log($"[NOVR.Perf] Frame intervals with video {_videoFrames} frames {_videoTime * 1000 / _videoFrames:F1} ms, " +
                      $"without {_otherFrames} frames {_otherTime * 1000 / Mathf.Max(1, _otherFrames):F1} ms");
        _videoTime = _otherTime = 0;
        _videoFrames = _otherFrames = 0;
    }

    private void FilterAndOptimizeCameras(List<Camera> cameras)
    {
        if (cameras == null || cameras.Count == 0)
            return;

        var hasMap = false;
        var hasTargetCam = false;
        for (var i = 0; i < cameras.Count; i++)
        {
            var cam = cameras[i];
            if (cam == null) continue;

            var role = GetCameraRole(cam);
            if (role == CameraRole.None) continue;

            if (role == CameraRole.TacScreen) hasMap = true;
            if (role == CameraRole.TargetCam)
            {
                hasTargetCam = true;
                ApplyTargetCameraOptimization(cam);
            }
        }

        if (BootHandler.IsBooting) return;
        var now = Time.unscaledTime;
        var dt = Time.unscaledDeltaTime;
        var videoDue = _video.Due(Time.frameCount, now, dt, hasTargetCam, true);
        var mapDue = _map.Due(Time.frameCount, now, dt, hasMap, false);
        RecordFrame(videoDue);
        if (!hasMap && !hasTargetCam) return;

        for (var i = cameras.Count - 1; i >= 0; i--)
        {
            var cam = cameras[i];
            if (cam == null) continue;

            var role = GetCameraRole(cam);
            var skip = role switch
            {
                CameraRole.TacScreen => !mapDue,
                CameraRole.TargetCam or CameraRole.TargetCamUi => hasTargetCam && !videoDue,
                _ => false
            };
            if (skip)
                cameras.RemoveAt(i);
        }
    }

    // Extremely narrow video projections can request high-detail meshes
    // across the entire view distance. Limit only the offscreen LOD calculation.
    [HarmonyPatch(typeof(UniversalRenderer), nameof(UniversalRenderer.SetupCullingParameters))]
    private static class VideoLodPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ref ScriptableCullingParameters __0, ref CameraData __1)
        {
            var cam = __1.camera;
            if (cam == null || cam.targetTexture == null || _instance?.GetCameraRole(cam) != CameraRole.TargetCam)
                return;
            var lod = __0.lodParameters;
            if (lod.isOrthographic || lod.fieldOfView >= 30f) return;
            lod.fieldOfView = 30f;
            __0.lodParameters = lod;
        }
    }

    private CameraRole GetCameraRole(Camera cam)
    {
        var id = cam.GetInstanceID();
        if (_cameraRoles.TryGetValue(id, out var cached))
            return cached;

        if (_cameraRoles.Count >= MaxCachedCameraRoles)
            _cameraRoles.Clear();

        var name = cam.name;
        var role = name switch
        {
            "TargetCamera(Clone)" => CameraRole.TargetCam,
            "targetCamUICamera" => CameraRole.TargetCamUi,
            "screenCam" => CameraRole.TacScreen,
            _ => CameraRole.None,
        };
        _cameraRoles[id] = role;
        return role;
    }

    private void ApplyTargetCameraOptimization(Camera cam)
    {
        if (!_targetCameraDefaults.TryGetValue(cam, out var saved))
        {
            PruneDestroyedTargetCameras();
            var uacd = cam.GetComponent<UniversalAdditionalCameraData>();
            saved = (uacd, uacd != null && uacd.renderShadows, cam.allowMSAA);
            _targetCameraDefaults[cam] = saved;
        }

        if (saved.uacd != null && saved.uacd.renderShadows)
            saved.uacd.renderShadows = false;

        if (cam.allowMSAA)
            cam.allowMSAA = false;
    }

    private void RestoreAllTargetCameras()
    {
        foreach (var kvp in _targetCameraDefaults)
        {
            var cam = kvp.Key;
            if (cam == null) continue;

            var saved = kvp.Value;
            if (saved.uacd != null)
                saved.uacd.renderShadows = saved.renderShadows;

            cam.allowMSAA = saved.allowMsaa;
        }

        _targetCameraDefaults.Clear();
    }

    private void PruneDestroyedTargetCameras()
    {
        if (_targetCameraDefaults.Count == 0) return;

        _staleTargetCameras.Clear();
        foreach (var cam in _targetCameraDefaults.Keys)
        {
            if (cam == null)
                _staleTargetCameras.Add(cam!);
        }

        for (var i = 0; i < _staleTargetCameras.Count; i++)
            _targetCameraDefaults.Remove(_staleTargetCameras[i]);
    }

    private void HandleQualityLevelChanged(int previousQualityLevel, int currentQualityLevel) =>
        ApplyUrpSettings(logSummary: true);

    private void HandleConfigChanged(object sender, EventArgs args) => ApplyUrpSettings(logSummary: true);

    private void SubscribeConfigEvents()
    {
        var cfg = ModConfiguration.Instance;
        if (cfg == null) return;

        cfg.RenderScale.SettingChanged += HandleConfigChanged;
    }

    private void UnsubscribeConfigEvents()
    {
        var cfg = ModConfiguration.Instance;
        if (cfg == null) return;

        cfg.RenderScale.SettingChanged -= HandleConfigChanged;
    }

    private void RestoreUrpAssetDefaults()
    {
        if (_appliedUrpAsset == null)
            return;

        try
        {
            _appliedUrpAsset.renderScale = _defaultRenderScale;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NOVR.Perf] Failed to restore URP renderScale default: {ex.Message}");
        }

        _appliedUrpAsset = null;
    }

    private void ApplyUrpSettings(bool logSummary)
    {
        var cfg = ModConfiguration.Instance;
        if (cfg == null) return;

        var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if (urpAsset == null) return;

        if (_appliedUrpAsset != urpAsset)
        {
            RestoreUrpAssetDefaults();
            _defaultRenderScale = urpAsset.renderScale;
            _appliedUrpAsset = urpAsset;
        }

        try
        {
            var requestedScale = Mathf.Clamp(cfg.RenderScale.Value, 0.5f, 1.2f);
            var desiredScale = Mathf.Approximately(requestedScale, 1.0f) ? _defaultRenderScale : requestedScale;
            if (!Mathf.Approximately(urpAsset.renderScale, desiredScale))
                urpAsset.renderScale = desiredScale;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NOVR.Perf] Failed to set URP renderScale {cfg.RenderScale.Value:F2}: {ex.Message}");
        }

        if (logSummary)
        {
            Debug.Log($"[NOVR.Perf] URP state: renderScale={urpAsset.renderScale:F2}");
        }
    }
}
