using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.HarmonyPatches;
using NOVR.VrUi.SpecialBehavior;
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
    private static readonly AccessTools.FieldRef<global::CombatHUD, List<Unit>> TargetListRef =
        AccessTools.FieldRefAccess<global::CombatHUD, List<Unit>>("targetList");
    private static readonly AccessTools.FieldRef<global::CombatHUD, Dictionary<Unit, global::HUDUnitMarker>> MarkerLookupRef =
        AccessTools.FieldRefAccess<global::CombatHUD, Dictionary<Unit, global::HUDUnitMarker>>("markerLookup");
    private static readonly AccessTools.FieldRef<global::CombatHUD, List<global::HUDUnitMarker>> MarkersRef =
        AccessTools.FieldRefAccess<global::CombatHUD, List<global::HUDUnitMarker>>("markers");
    private static readonly ConditionalWeakTable<Transform, DepthScale> DepthScales = new();

    private sealed class DepthScale
    {
        internal Vector3 Original;
        internal float Factor;
        internal Vector3 ProjectionOrigin;
    }

    private static bool GetHidden(global::HUDUnitMarker marker) => HiddenRef(marker);
    private static Transform GetTransform(global::HUDUnitMarker marker) => TransformRef(marker);
    private static Sprite GetIcon(global::HUDUnitMarker marker) => IconRef(marker);
    private static float GetTimeCreated(global::HUDUnitMarker marker) => TimeCreatedRef(marker);
    private static Color GetColor(global::HUDUnitMarker marker) => ColorRef(marker);
    private static bool GetFlashing(global::HUDUnitMarker marker) => FlashingRef(marker);

    // A network despawn can leave a managed Unit with a destroyed Unity transform.
    // CombatHUD also refreshes one marker's visibility after the positioning loop.
    [PatchPrefix(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.UpdateVisibility))]
    private static bool HasLiveUnit(global::HUDUnitMarker __instance) => __instance.unit != null;

    [PatchPrefix(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.UpdatePosition))]
    private static bool UpdatePosition(
        global::HUDUnitMarker __instance,
        FactionHQ hq,
        GlobalPosition viewPosition,
        Vector3 cameraForward)
    {
        if (!HasLiveUnit(__instance))
        {
            HiddenRef(__instance) = true; // Also skip the following JammingDistortion call.
            if (__instance.image != null) __instance.image.enabled = false;
            return false;
        }

        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        var markerTransform = GetTransform(__instance);
        var useDepth = APIBus.UsesVrHudProjection && ModConfiguration.Instance.WorldSpaceContactIcons.Value;
        if (!useDepth || mainCamera == null || cockpitHudCamera == null)
            RestoreScale(markerTransform);
        if (mainCamera == null || cockpitHudCamera == null)
            return true;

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
                PlaceIcon(markerTransform, knownWorldPosition, mainCamera, cockpitHudCamera, useDepth);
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
            PlaceIcon(markerTransform, knownWorldPosition, mainCamera, cockpitHudCamera, useDepth);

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

    private static void PlaceIcon(Transform marker, Vector3 worldPosition, Camera main, Camera hud, bool useDepth)
    {
        if (!VrHudProjectionHelper.TryProjectToCockpitHud(worldPosition, out var position)) return;
        if (useDepth)
        {
            var range = Vector3.Distance(worldPosition, main.transform.position);
            var factor = HudCueProjection.ContactRadius(range, ModConfiguration.Instance.LinearContactDepth.Value) /
                         HudCueProjection.Radius;
            var origin = hud.transform.position;
            position = Vector3.LerpUnclamped(origin, position, factor);
            ApplyScale(marker, factor).ProjectionOrigin = origin;
        }
        marker.position = position;
    }

    private static DepthScale ApplyScale(Transform transform, float factor)
    {
        var scale = DepthScales.GetValue(transform, static item => new DepthScale { Original = item.localScale });
        scale.Factor = factor;
        transform.localScale = scale.Original * factor;
        return scale;
    }

    [HarmonyPatch(typeof(global::CombatHUD), "TargetSelect")]
    internal static class SelectionPatch
    {
        private static readonly AccessTools.FieldRef<global::CombatHUD, Image> DesignatorRef =
            AccessTools.FieldRefAccess<global::CombatHUD, Image>("targetDesignator");

        [HarmonyPrefix, HarmonyPriority(Priority.Last)]
        private static bool SelectPointedContact(global::CombatHUD __instance, bool __0)
        {
            if (!APIBus.UsesVrHudProjection || global::DynamicMap.mapMaximized) return true;
            var designator = DesignatorRef(__instance);
            var camera = APIBus.CockpitHudCamera;
            if (designator == null || camera == null ||
                !designator.TryGetComponent<NOVRTargetDesignatorBehavior>(out var selector) || !selector.isActiveAndEnabled)
                return true;

            selector.AlignToAim(camera.transform);
            if (__0 || !__instance.drawUnitMarkers) return true;

            var candidate = FindPointedContact(__instance, designator.transform.position);
            if (candidate != null)
                __instance.SelectUnit(candidate.unit);
            return false;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var image = AccessTools.Field(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.image));
            var getTransform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
            var getPosition = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.position));
            var selectionPosition = AccessTools.Method(typeof(HUDUnitMarkerPatch), nameof(GetSelectionPosition));
            var match = -1;
            for (var i = 2; i < code.Count; i++)
            {
                if (!code[i - 2].LoadsField(image) || !code[i - 1].Calls(getTransform) || !code[i].Calls(getPosition))
                    continue;
                if (match >= 0)
                {
                    NOVRLog.Warning("TargetSelect has multiple contact position reads. The contact-depth selection patch was skipped.");
                    return code;
                }
                match = i;
            }

            if (match < 0)
                NOVRLog.Warning("TargetSelect contact position read was not found.");
            else
            {
                code[match].opcode = OpCodes.Call;
                code[match].operand = selectionPosition;
            }
            return code;
        }

    }

    internal static global::HUDUnitMarker? FindPointedContact(global::CombatHUD combat, Vector3 aim)
    {
        if (combat == null || combat.aircraft == null || combat.aircraft.disabled || !combat.drawUnitMarkers ||
            BootHandler.IsBooting || global::DynamicMap.mapMaximized) return null;

        var filter = SceneSingleton<TargetListSelector>.i;
        if (filter == null) return null;
        var targets = TargetListRef(combat);
        global::HUDUnitMarker? closest = null;
        // Keep the stock single-select aperture on the shared HUD sphere.
        var bestDistanceSquared = 100f * 100f;
        foreach (var marker in MarkersRef(combat))
        {
            if (marker == null || marker.selected || marker.unit == null || marker.unit.disabled ||
                marker.image == null || !marker.image.isActiveAndEnabled || targets.Contains(marker.unit)) continue;
            var distanceSquared = (GetSelectionPosition(marker.image.transform) - aim).sqrMagnitude;
            if (distanceSquared >= bestDistanceSquared || filter.CheckExclusions(marker.unit)) continue;
            closest = marker;
            bestDistanceSquared = distanceSquared;
        }
        return closest;
    }

    // Convert the displayed position back to the selection sphere, including any scaled jamming offset.
    private static Vector3 GetSelectionPosition(Transform marker)
    {
        var position = marker.position;
        return DepthScales.TryGetValue(marker, out var scale)
            ? Vector3.LerpUnclamped(scale.ProjectionOrigin, position, 1f / scale.Factor)
            : position;
    }

    private static void RestoreScale(Transform transform)
    {
        if (!DepthScales.TryGetValue(transform, out var scale)) return;
        transform.localScale = scale.Original;
        DepthScales.Remove(transform);
    }

    // These stock methods assign an absolute size for compact, expanded and selected icons.
    [PatchPostfix(typeof(global::HUDUnitMarker), "UpdateMaximized")]
    private static void UpdateMaximized(global::HUDUnitMarker __instance) => RefreshStockScale(GetTransform(__instance));

    [PatchPostfix(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.SelectMarker))]
    private static void SelectMarker(global::HUDUnitMarker __instance) => RefreshStockScale(GetTransform(__instance));

    private static void RefreshStockScale(Transform marker)
    {
        if (!DepthScales.TryGetValue(marker, out var scale)) return;
        scale.Original = marker.localScale;
        marker.localScale = scale.Original * scale.Factor;
    }

    [PatchPrefix(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.JammingDistortion))]
    private static void BeforeJamming(global::HUDUnitMarker __instance, out Vector3 __state) =>
        __state = GetTransform(__instance).position;

    [PatchPostfix(typeof(global::HUDUnitMarker), nameof(global::HUDUnitMarker.JammingDistortion))]
    private static void AfterJamming(global::HUDUnitMarker __instance, Vector3 __state)
    {
        var marker = GetTransform(__instance);
        if (DepthScales.TryGetValue(marker, out var scale))
            marker.position = Vector3.LerpUnclamped(__state, marker.position, scale.Factor);
    }

    [PatchPostfix(typeof(global::CombatHUD), "ShowTargetInfo")]
    private static void ScaleTargetInfo(global::CombatHUD __instance, bool __result)
    {
        var info = TargetInfoRef(__instance);
        if (info == null) return;
        var targets = TargetListRef(__instance);
        if (__result && __instance.drawUnitMarkers && ModConfiguration.Instance.WorldSpaceContactIcons.Value &&
            MarkerLookupRef(__instance).TryGetValue(targets[0], out var marker) && marker.image != null &&
            DepthScales.TryGetValue(GetTransform(marker), out var scale))
            ApplyScale(info.transform, scale.Factor);
        else
            RestoreScale(info.transform);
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
