using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace NOVR.VrCamera;

/// <summary>
/// Applies Unity 6.3 URP and cockpit MFD performance optimizations:
/// disables shadows/MSAA on TargetCamera(Clone), syncs cockpit MFD cameras to 30 Hz while
/// TargetCam/LandingCam is active (or 20 Hz for TacScreen alone once cockpit boot finishes),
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

    // 30 Hz while TargetCam/LandingCam video is active; 20 Hz when only TacScreen is active
    // (matching TacScreen.Update()'s 0.05s content update interval).
    private const float TargetCamIntervalSeconds = 1f / 30f;
    private const float TacScreenIntervalSeconds = 0.05f;
    private const int MaxCachedCameraRoles = 128;

    private static XrPerformanceController? _instance;

    private UniversalRenderPipelineAsset? _appliedUrpAsset;
    private float _defaultRenderScale = 1.0f;
    private float _nextMfdRenderTime = float.NegativeInfinity;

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

    private void FilterAndOptimizeCameras(List<Camera> cameras)
    {
        if (cameras == null || cameras.Count == 0)
            return;

        var hasMfdCamera = false;
        var hasTargetCam = false;
        for (var i = 0; i < cameras.Count; i++)
        {
            var cam = cameras[i];
            if (cam == null) continue;

            var role = GetCameraRole(cam);
            if (role == CameraRole.None) continue;

            hasMfdCamera = true;
            if (role == CameraRole.TargetCam)
            {
                hasTargetCam = true;
                ApplyTargetCameraOptimization(cam);
            }
        }

        if (!hasMfdCamera || BootHandler.IsBooting)
            return;

        // Use unscaledTime so MFDs never freeze when paused (timeScale == 0) or slow-mo.
        // Deadline accumulator averages the exact 30/20 Hz cadence at any headset refresh rate
        // (72/80/90/120 Hz) instead of rounding down to whole headset frames.
        var now = Time.unscaledTime;
        var interval = hasTargetCam ? TargetCamIntervalSeconds : TacScreenIntervalSeconds;
        if (now + interval < _nextMfdRenderTime)
            _nextMfdRenderTime = float.NegativeInfinity;

        if (now >= _nextMfdRenderTime)
        {
            _nextMfdRenderTime += interval;
            if (_nextMfdRenderTime <= now)
                _nextMfdRenderTime = now + interval;
            return;
        }

        for (var i = cameras.Count - 1; i >= 0; i--)
        {
            var cam = cameras[i];
            if (cam == null) continue;

            if (GetCameraRole(cam) != CameraRole.None)
                cameras.RemoveAt(i);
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
