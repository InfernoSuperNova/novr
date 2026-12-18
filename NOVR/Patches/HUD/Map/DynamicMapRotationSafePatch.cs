using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD.Map;

internal static class DynamicMapRotationSafePatch
{
    private const float MinimumMapImageAlpha = 1.0f;
    private static readonly AccessTools.FieldRef<global::DynamicMap, Image> MapBackgroundRef =
        AccessTools.FieldRefAccess<global::DynamicMap, Image>("mapBackground");
    private static readonly AccessTools.FieldRef<global::DynamicMap, Vector3> MapTargetRef =
        AccessTools.FieldRefAccess<global::DynamicMap, Vector3>("mapTarget");
    private static readonly AccessTools.FieldRef<global::DynamicMap, bool> IsJumpingRef =
        AccessTools.FieldRefAccess<global::DynamicMap, bool>("isJumping");
    private static CanvasGroup? _minimapCanvasGroup;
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
            _minimapCanvasGroup = __instance.gameObject.GetComponent<CanvasGroup>();
            if (_minimapCanvasGroup == null)
            {
                _minimapCanvasGroup = __instance.gameObject.AddComponent<CanvasGroup>();
                _minimapCanvasGroup.interactable = true;
                _minimapCanvasGroup.blocksRaycasts = true;
                _minimapCanvasGroup.ignoreParentGroups = false;
                _minimapCanvasGroup.alpha = 1.0f;
            }
        }
    }

    [HarmonyPatch(typeof(global::DynamicMap), "Minimize")]
    private static class MinimizePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (_minimapCanvasGroup == null) return;
            var config = ModConfiguration.Instance;
            if (config == null) return;
            _minimapCanvasGroup.alpha = Mathf.Clamp01(config.HudMinimapOpacity.Value);
        }
    }

    [HarmonyPatch(typeof(global::DynamicMap), "Maximize")]
    private static class MaximizePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (_minimapCanvasGroup == null) return;
            _minimapCanvasGroup.alpha = 1.0f;
        }
    }

    [HarmonyPatch(typeof(global::DynamicMap), "CenterMinimizedMap")]
    private static class CenterMinimizedMapPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(global::DynamicMap __instance)
        {
            var combatHud = SceneSingleton<CombatHUD>.i;
            if (combatHud == null || combatHud.aircraft == null)
                return false;

            var cameraPosition = SceneSingleton<CameraStateManager>.i.transform.position.ToGlobalPosition().AsVector3() * __instance.mapDisplayFactor;
            var aircraftForward = combatHud.aircraft.transform.forward with { y = 0.0f };
            var viewForward = APIBus.MainCamera != null
                ? APIBus.MainCamera.transform.forward
                : SceneSingleton<CameraStateManager>.i.transform.forward;
            viewForward.y = 0.0f;
            if (viewForward.sqrMagnitude <= Mathf.Epsilon)
                viewForward = aircraftForward;
            var mapFocusPosition = cameraPosition + aircraftForward.normalized * __instance.mapDisplayFactor * 4000.0f;

            var viewYaw = Quaternion.LookRotation(viewForward.normalized, Vector3.up).eulerAngles.y;
            __instance.mapImage.transform.localEulerAngles = new Vector3(0.0f, 0.0f, combatHud.aircraft.transform.eulerAngles.y);
            __instance.mapImage.transform.localPosition = MapOffsetToLocalPosition(__instance, mapFocusPosition);
            __instance.viewIndicator.transform.localPosition = new Vector3(cameraPosition.x, cameraPosition.z, 0.0f);
            __instance.viewIndicator.transform.eulerAngles = new Vector3(
                0.0f,
                0.0f,
                __instance.mapImage.transform.eulerAngles.z - viewYaw);
            return false;
        }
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
        return Quaternion.Euler(0.0f, 0.0f, map.mapImage.transform.localEulerAngles.z) *
               new Vector3(-mapPosition.x, -mapPosition.z, 0.0f) *
               scale;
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
