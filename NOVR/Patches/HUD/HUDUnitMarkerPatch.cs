using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.HarmonyPatches;
using NuclearOption.UIStyleSystem;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD;

// Ensures our hud markers are in our VR UI camera's space
internal static class HUDUnitMarkerPatch
{
    private static readonly AccessTools.FieldRef<global::HUDUnitMarker, bool> HiddenRef =
        AccessTools.FieldRefAccess<global::HUDUnitMarker, bool>("hidden");
    private static readonly AccessTools.FieldRef<global::HUDUnitMarker, Transform> TransformRef =
        AccessTools.FieldRefAccess<global::HUDUnitMarker, Transform>("_transform");
    private static readonly AccessTools.FieldRef<global::HUDUnitMarker, Sprite> IconRef =
        AccessTools.FieldRefAccess<global::HUDUnitMarker, Sprite>("icon");
    private static readonly AccessTools.FieldRef<global::HUDUnitMarker, float> TimeCreatedRef =
        AccessTools.FieldRefAccess<global::HUDUnitMarker, float>("timeCreated");
    private static readonly AccessTools.FieldRef<global::HUDUnitMarker, Color> ColorRef =
        AccessTools.FieldRefAccess<global::HUDUnitMarker, Color>("color");
    private static readonly AccessTools.FieldRef<global::HUDUnitMarker, bool> FlashingRef =
        AccessTools.FieldRefAccess<global::HUDUnitMarker, bool>("flashing");
    private static readonly AccessTools.FieldRef<global::CombatHUD, Image> TargetArrowRef =
        AccessTools.FieldRefAccess<global::CombatHUD, Image>("targetArrow");
    private static readonly AccessTools.FieldRef<global::CombatHUD, Transform> TargetArrowTailRef =
        AccessTools.FieldRefAccess<global::CombatHUD, Transform>("targetArrowTail");
    private static readonly AccessTools.FieldRef<global::CombatHUD, TextMeshProUGUI> TargetTextRef =
        AccessTools.FieldRefAccess<global::CombatHUD, TextMeshProUGUI>("targetText");
    private static readonly AccessTools.FieldRef<global::CombatHUD, TextMeshProUGUI> TargetInfoRef =
        AccessTools.FieldRefAccess<global::CombatHUD, TextMeshProUGUI>("targetInfo");

    private static bool GetHidden(global::HUDUnitMarker marker) => HiddenRef(marker);
    private static Transform GetTransform(global::HUDUnitMarker marker) => TransformRef(marker);
    private static Sprite GetIcon(global::HUDUnitMarker marker) => IconRef(marker);
    private static float GetTimeCreated(global::HUDUnitMarker marker) => TimeCreatedRef(marker);
    private static Color GetColor(global::HUDUnitMarker marker) => ColorRef(marker);
    private static bool GetFlashing(global::HUDUnitMarker marker) => FlashingRef(marker);

    [PatchPrefix(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.UpdatePosition))]
    private static bool UpdatePosition(
        global::HUDUnitMarker __instance,
        FactionHQ hq,
        GlobalPosition viewPosition,
        Vector3 cameraForward)
    {
        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (mainCamera == null || cockpitHudCamera == null)
            return true;

        var markerTransform = GetTransform(__instance);
        markerTransform.rotation = cockpitHudCamera.transform.rotation;

        var combatHud = SceneSingleton<CombatHUD>.i;
        var targetInfo = combatHud != null ? TargetInfoRef(combatHud) : null;
        if (targetInfo != null)
            targetInfo.transform.rotation = cockpitHudCamera.transform.rotation;

        if (GetHidden(__instance))
            return false;

        GlobalPosition knownPosition = __instance.unit.GlobalPosition();
        if (__instance.outdated && !hq.TryGetKnownPosition(__instance.unit, out knownPosition))
            return false;

        var knownWorldPosition = knownPosition.ToLocalPosition();
        if (__instance.selected)
        {
            if (VrHudProjectionHelper.PinToScreenEdge(knownWorldPosition, out var rayToScreen, out _))
            {
                __instance.image.enabled = false;
                if (VrHudProjectionHelper.TryProjectDirectionToCockpitHud(knownWorldPosition, out var targetHudPosition))
                    SetTargetArrow(SceneSingleton<CombatHUD>.i, true, rayToScreen, targetHudPosition,
                        -cockpitHudCamera.transform.forward, cockpitHudCamera);
            }
            else
            {
                __instance.image.enabled = true;
                if (VrHudProjectionHelper.TryProjectToCockpitHud(knownWorldPosition, out var targetHudPosition))
                    markerTransform.position = targetHudPosition;
                SetTargetArrow(SceneSingleton<CombatHUD>.i, false, Vector3.zero, Vector3.zero, Vector3.zero,
                    cockpitHudCamera);
            }

            if (!__instance.unit.HasRadarEmission())
                return false;

            if (__instance.unit.radar is Radar radar && radar.IsJammed())
            {
                if (__instance.image.sprite == GameAssets.i.targetUnitSpriteJammed)
                    return false;
                __instance.image.sprite = GameAssets.i.targetUnitSpriteJammed;
            }
            else
            {
                if (__instance.image.sprite != GameAssets.i.targetUnitSpriteJammed)
                    return false;
                __instance.image.sprite = DynamicMap.GetFactionMode(__instance.unit.NetworkHQ) == FactionMode.Friendly
                    ? GameAssets.i.targetUnitSpriteFriendly
                    : GetIcon(__instance);
            }
        }
        else if (Vector3.Dot(knownWorldPosition - mainCamera.transform.position, mainCamera.transform.forward) < 0.0f)
        {
            if (!__instance.image.enabled)
                return false;
            __instance.image.enabled = false;
        }
        else
        {
            if (!__instance.image.enabled)
                __instance.image.enabled = true;
            if (VrHudProjectionHelper.TryProjectToCockpitHud(knownWorldPosition, out var targetHudPosition))
                markerTransform.position = targetHudPosition;

            if (__instance.fresh)
            {
                var markerColor = GetColor(__instance);
                var warningColor = ThemeManager.Active.ColorTheme.Warning;
                var t = Time.timeSinceLevelLoad - GetTimeCreated(__instance);
                __instance.image.color = Color.Lerp(markerColor + warningColor, markerColor, t);
                if (t > 1.0f)
                    __instance.fresh = false;
            }

            if (!GetFlashing(__instance))
                return false;
            var flashingColor = GetColor(__instance);
            var flashingWarningColor = ThemeManager.Active.ColorTheme.Warning;
            __instance.image.color = Color.Lerp(
                flashingColor + flashingWarningColor,
                flashingColor,
                Mathf.Sin(Time.timeSinceLevelLoad * 20f) + 0.5f);
        }

        return false;
    }

    private static void SetTargetArrow(
        global::CombatHUD instance,
        bool enabled,
        Vector3 position,
        Vector3 targetPosition,
        Vector3 up,
        Component screenSpaceCamera)
    {
        var targetArrow = TargetArrowRef(instance);
        var targetArrowTail = TargetArrowTailRef(instance);
        var targetText = TargetTextRef(instance);
        if (targetArrow == null || targetArrowTail == null || targetText == null)
            return;

        targetArrow.enabled = enabled;
        targetText.enabled = enabled;
        targetText.transform.rotation = screenSpaceCamera.transform.rotation;
        if (!enabled)
            return;

        targetArrow.transform.position = position;
        targetText.transform.position = targetArrowTail.position;
        var desiredUp = targetPosition - position;
        if (desiredUp.sqrMagnitude <= Mathf.Epsilon)
            desiredUp = targetArrow.transform.up;
        desiredUp.Normalize();

        var desiredForward = -up;
        if (desiredForward.sqrMagnitude <= Mathf.Epsilon)
            desiredForward = APIBus.CockpitHudCamera.transform.forward;

        desiredForward = Vector3.ProjectOnPlane(desiredForward, desiredUp);
        if (desiredForward.sqrMagnitude <= Mathf.Epsilon)
            desiredForward = Vector3.ProjectOnPlane(APIBus.CockpitHudCamera.transform.forward, desiredUp);
        if (desiredForward.sqrMagnitude <= Mathf.Epsilon)
            desiredForward = Vector3.Cross(desiredUp, APIBus.CockpitHudCamera.transform.right);

        targetArrow.transform.rotation = Quaternion.LookRotation(desiredForward.normalized, desiredUp);
    }
}
