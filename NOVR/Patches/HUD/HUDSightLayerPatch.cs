using System;
using HarmonyLib;
using NOVR.Diagnostics;
using NOVR.PatchHelper;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD;

internal static class HUDSightLayerPatch
{
    private static readonly AccessTools.FieldRef<CombatHUD, HUDWeaponState> WeaponStateRef =
        AccessTools.FieldRefAccess<CombatHUD, HUDWeaponState>("weaponState");

    [PatchPostfix(typeof(CombatHUD), "ShowWeaponStation")]
    private static void ShowWeaponStation(CombatHUD __instance)
    {
        if (!APIBus.UsesVrHudProjection) return;
        var state = WeaponStateRef(__instance);
        if (state is not (HUDBoresightState or HUDBombingState)) return;

        // Instantiating under a Transform does not inherit its GameObject layer.
        var originalLayer = state.gameObject.layer;
        LayerHelper.SetLayerRecursive(state.transform, LayerHelper.GetVrUiLayer());
        if (!state.TryGetComponent<SightRenderProbe>(out _))
            state.gameObject.AddComponent<SightRenderProbe>();
        var profile = APIBus.SyntheticHudCamera != null ? Environment.GetEnvironmentVariable("NOVR_HUD_TEST_PROFILE") : null;
        if (profile is "mission-sight-mesh" or "mission-instruments-mesh")
        {
            var shader = Shader.Find("Sprites/Default");
            if (shader != null && shader.isSupported)
                foreach (var image in state.GetComponentsInChildren<Image>(true))
                {
                    var gunCross = state is HUDBoresightState && image.gameObject == state.gameObject;
                    var width = gunCross ? 16f : image.name == "alignmentBar" ? 2f : 0;
                    SightMeshExperiment.Attach(image, shader, width, preserveAspect: gunCross);
                }
        }
        if (profile == "mission-canvas-style")
            foreach (var image in state.GetComponentsInChildren<Image>(true))
            {
                var gunCross = state is HUDBoresightState && image.gameObject == state.gameObject;
                if (!gunCross && image.name != "alignmentBar") continue;
                if (image.TryGetComponent<CanvasSightStyleExperiment>(out _)) continue;
                var style = image.gameObject.AddComponent<CanvasSightStyleExperiment>();
                style.MinimumWidthAt480 = gunCross ? 16 : 2;
                style.PreserveAspect = gunCross;
                style.TintNeutralVertices = gunCross;
                image.SetVerticesDirty();
            }
        Debug.Log($"[NOVR] Attached {state.GetType().Name} to VR HUD layer (prefab layer {originalLayer})");
    }
}

[DefaultExecutionOrder(900)]
public sealed class SightRenderProbe : MonoBehaviour
{
    private Graphic[] _graphics = null!;
    private float _nextSample;
    private int _samples;

    private void Start() => _graphics = GetComponentsInChildren<Graphic>(true);

    private void LateUpdate()
    {
        if (_samples >= 5 || Time.unscaledTime < _nextSample) return;
        _samples++;
        _nextSample = Time.unscaledTime + 2f;
        var camera = APIBus.CockpitHudCamera;
        foreach (var graphic in _graphics)
        {
            if (graphic == null) continue;
            var point = camera.WorldToViewportPoint(graphic.rectTransform.TransformPoint(graphic.rectTransform.rect.center));
            var canvas = graphic.canvas;
            Debug.Log($"[NOVR.Sight] {name}/{graphic.name} active={graphic.isActiveAndEnabled} " +
                      $"culled={graphic.canvasRenderer.cull} alpha={graphic.canvasRenderer.GetInheritedAlpha():F2} " +
                      $"viewport={point:F2} layer={graphic.gameObject.layer} canvas={canvas?.name} " +
                      $"scale={graphic.rectTransform.lossyScale:F3}");
        }
    }
}
