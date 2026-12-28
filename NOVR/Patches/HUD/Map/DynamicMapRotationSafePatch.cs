using NOVR.VrUi.HarmonyPatches;
using NOVR.VrUi.SpecialBehavior;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD.Map;

internal static class DynamicMapRotationSafePatch
{
    private const float MinimumMapImageAlpha = 1.0f;
    private static readonly AccessTools.FieldRef<global::DynamicMap, Image> MapBackgroundRef =
        AccessTools.FieldRefAccess<global::DynamicMap, Image>("mapBackground");
    private static readonly AccessTools.FieldRef<global::DynamicMap, RectTransform> HudMapAnchorRef =
        AccessTools.FieldRefAccess<global::DynamicMap, RectTransform>("hudMapAnchor");
    private static readonly AccessTools.FieldRef<global::DynamicMap, float> MinimizedScaleRef =
        AccessTools.FieldRefAccess<global::DynamicMap, float>("mapScaleMinimized");
    private static readonly AccessTools.FieldRef<global::DynamicMap, Vector3> MapTargetRef =
        AccessTools.FieldRefAccess<global::DynamicMap, Vector3>("mapTarget");
    private static readonly AccessTools.FieldRef<global::DynamicMap, bool> IsJumpingRef =
        AccessTools.FieldRefAccess<global::DynamicMap, bool>("isJumping");
    private static Vector3 _lastHorizontalView = Vector3.forward;
    private static Vector3 _lastHorizontalMount = Vector3.forward;
    private static GameObject? _cachedMapImageGo;
    private static Image? _cachedMapImage;

    [HarmonyPatch(typeof(global::DynamicMap), "CenterMap")]
    private static class CenterMapPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(global::DynamicMap __instance)
        {
            var cameraPosition = SceneSingleton<CameraStateManager>.i.transform.GlobalPosition().AsVector3() * __instance.mapDisplayFactor;
            __instance.mapImage.transform.localPosition = MapOffsetToLocalPosition(__instance, cameraPosition);
            return false;
        }
    }

    [HarmonyPatch(typeof(global::DynamicMap), "Awake")]
    private static class AwakePatch
    {
        [HarmonyPostfix]
        private static void Postfix(global::DynamicMap __instance)
        {
            _lastHorizontalView = _lastHorizontalMount = Vector3.forward;
        }
    }

    // DynamicMap reparents the same canvas with worldPositionStays=true.
    // It resets translation and scale, but retains the old parent's tilt.
    internal static void AlignMap(global::DynamicMap map)
    {
        var full = global::DynamicMap.mapMaximized;
        var root = map.transform;
        root.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        root.localScale = Vector3.one;
        if (full && map.mapImage != null)
            map.mapImage.transform.localRotation = Quaternion.identity;
        if (!map.TryGetComponent<CanvasGroup>(out var group))
            group = map.gameObject.AddComponent<CanvasGroup>();
        group.alpha = full ? 1f : Mathf.Clamp01(ModConfiguration.Instance.HudMinimapOpacity.Value);
        // A map can be attached after the parent canvas was converted for VR.
        LayerHelper.SetLayerRecursive(root, LayerHelper.GetVrUiLayer());
        MaskHelper.ReplaceStencilMasksWithRectMasks(root);
        Debug.Log($"[NOVR] Map full={full} parent={root.parent?.name} active={map.gameObject.activeInHierarchy} alpha={group.alpha}");
    }

    internal static bool AttachInitialMinimap(global::DynamicMap map)
    {
        if (!APIBus.UsesVrHudProjection || global::DynamicMap.mapMaximized ||
            CameraStateManager.cameraMode != CameraMode.cockpit) return false;
        var anchor = GetMinimapAnchor(map);
        if (anchor == null || map.transform.parent == anchor ||
            anchor.GetComponentInParent<NOVRHMDBehavior>() == null) return false;
        if (map.TryGetComponent<NOVRDynamicMapBehavior>(out var behavior) && behavior.FollowsAnchor(anchor)) return false;

        // Stock Minimize skips its reparenting branch when the map was
        // initialized as minimized, even if it is still in the full canvas.
        var fullCanvas = map.maximizedMapCanvas;
        var wasInFullCanvas = fullCanvas != null && map.transform.IsChildOf(fullCanvas.transform);
        var rect = (RectTransform)map.transform;
        rect.SetParent(anchor, false);
        rect.sizeDelta = Vector2.one * MinimizedScaleRef(map);
        var background = MapBackgroundRef(map);
        background.rectTransform.sizeDelta = rect.sizeDelta + Vector2.one * 20;
        background.enabled = false;
        if (wasInFullCanvas) fullCanvas!.gameObject.SetActive(false);
        AlignMap(map);
        return true;
    }

    internal static RectTransform? GetMinimapAnchor(global::DynamicMap map) => HudMapAnchorRef(map);

    [HarmonyPatch(typeof(global::DynamicMap), "Minimize")]
    private static class MinimizePatch
    {
        [HarmonyPostfix]
        private static void Postfix(global::DynamicMap __instance)
        {
            if (!global::DynamicMap.mapMaximized && !AttachInitialMinimap(__instance)) AlignMap(__instance);
        }
    }

    [HarmonyPatch(typeof(global::DynamicMap), "Maximize")]
    private static class MaximizePatch
    {
        [HarmonyPostfix]
        private static void Postfix(global::DynamicMap __instance)
        {
            if (global::DynamicMap.mapMaximized) AlignMap(__instance);
        }
    }

    [HarmonyPatch(typeof(global::DynamicMap), "CenterMinimizedMap")]
    private static class CenterMinimizedMapPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(global::DynamicMap __instance)
        {
            // The detached VR map centers after layout. Keep the existing timing elsewhere.
            if (APIBus.UsesVrHudProjection && !global::DynamicMap.mapMaximized &&
                CameraStateManager.cameraMode == CameraMode.cockpit &&
                __instance.TryGetComponent<NOVRDynamicMapBehavior>(out var behavior) &&
                behavior.isActiveAndEnabled && GetMinimapAnchor(__instance) is { } anchor &&
                behavior.FollowsAnchor(anchor)) return false;
            CenterMinimap(__instance, null);
            return false;
        }
    }

    internal static void CenterMinimap(global::DynamicMap map, Quaternion? mount)
    {
        var combatHud = SceneSingleton<CombatHUD>.i;
        if (combatHud == null || combatHud.aircraft == null || map.mapImage == null || map.viewIndicator == null)
            return;

        var camera = SceneSingleton<CameraStateManager>.i;
        var position = camera.transform.position.ToGlobalPosition().AsVector3() * map.mapDisplayFactor;
        var view = APIBus.MainCamera != null ? APIBus.MainCamera.transform : camera.transform;
        var forward = view.forward;
        if (mount.HasValue && APIBus.MainCamera != null && APIBus.CockpitHudCamera != null)
        {
            // The HUD camera is aircraft-relative. Convert its mount into scene space.
            forward = HudLayoutMath.MapForward(view.rotation,
                Quaternion.Inverse(APIBus.CockpitHudCamera.transform.rotation), mount.Value);
        }

        _lastHorizontalMount = HudLayoutMath.HorizontalHeading(forward, _lastHorizontalMount);
        _lastHorizontalView = HudLayoutMath.HorizontalHeading(view.forward, _lastHorizontalView);
        var yaw = Mathf.Atan2(_lastHorizontalMount.x, _lastHorizontalMount.z) * Mathf.Rad2Deg;
        var viewYaw = Mathf.Atan2(_lastHorizontalView.x, _lastHorizontalView.z) * Mathf.Rad2Deg;
        var focus = position + _lastHorizontalMount * (map.mapDisplayFactor * 4000f);
        map.mapImage.transform.localRotation = Quaternion.AngleAxis(yaw, Vector3.forward);
        map.mapImage.transform.localPosition = MapOffsetToLocalPosition(map, focus);
        // The view cone still points where the player looks, even on an aircraft-fixed map.
        map.viewIndicator.transform.localPosition = new Vector3(position.x, position.z, 0);
        map.viewIndicator.transform.localRotation = Quaternion.AngleAxis(-viewYaw, Vector3.forward);
    }

    [HarmonyPatch(typeof(global::DynamicMap), "JumptoTarget")]
    private static class JumpToTargetPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(global::DynamicMap __instance)
        {
            var currentPosition = __instance.mapImage.transform.localPosition;
            var targetPosition = MapOffsetToLocalPosition(__instance, MapTargetRef(__instance));
            __instance.mapImage.transform.localPosition = Vector3.Lerp(currentPosition, targetPosition, 0.05f);
            if (Vector3.Distance(currentPosition, targetPosition) < 0.1f)
            {
                MapTargetRef(__instance) = Vector3.zero;
                IsJumpingRef(__instance) = false;
            }

            return false;
        }
    }
    
    [HarmonyPatch(typeof(global::DynamicMap), "Update")]
    private static class UpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix(global::DynamicMap __instance)
        {
            var mapImageGo = __instance.mapImage;
            if (!ReferenceEquals(_cachedMapImageGo, mapImageGo) || _cachedMapImage == null)
            {
                _cachedMapImageGo = mapImageGo;
                _cachedMapImage = mapImageGo != null ? mapImageGo.GetComponent<Image>() : null;
            }

            var mapImage = _cachedMapImage;
            if (mapImage == null)
                return;

            var color = mapImage.color;
            color.a = Mathf.Max(color.a, MinimumMapImageAlpha);
            mapImage.color = color;
            mapImage.material = null;
        }
    }

    internal static Vector3 MapOffsetToLocalPosition(global::DynamicMap map, Vector3 mapPosition)
    {
        var scale = map.mapImage.transform.localScale.x * GetMapBackgroundTransform(map).localScale.x;
        return HudLayoutMath.MapOffset(mapPosition, map.mapImage.transform.localEulerAngles.z, scale);
    }

    internal static float LocalSignedAngle(Vector3 fromLocalPosition, Vector3 toLocalPosition)
    {
        var delta = toLocalPosition - fromLocalPosition;
        return -Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
    }

    internal static Transform GetMapBackgroundTransform(global::DynamicMap map)
    {
        return MapBackgroundRef(map).transform;
    }

}
