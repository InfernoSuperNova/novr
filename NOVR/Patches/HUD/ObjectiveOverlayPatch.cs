using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.HarmonyPatches;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD;

internal static class ObjectiveOverlayPatch
{
    private static readonly FieldInfo ObjectivePointerField = AccessTools.Field(typeof(ObjectiveOverlay), "objectivePointer");
    private static readonly FieldInfo ObjectiveDotField = AccessTools.Field(typeof(ObjectiveOverlay), "objectiveDot");
    private static readonly FieldInfo SizeIndicatorField = AccessTools.Field(typeof(ObjectiveOverlay), "sizeIndicator");
    private static readonly FieldInfo PointerTailField = AccessTools.Field(typeof(ObjectiveOverlay), "pointerTail");
    private static readonly FieldInfo HiddenField = AccessTools.Field(typeof(ObjectiveOverlay), "hidden");
    private static readonly FieldInfo OverlaysField = AccessTools.Field(typeof(ObjectiveOverlayManager), "overlays");

    // Move the dot and ring to the layer the arrow uses, this stops the marker from being misaligned and skewing when off center of the HUD.
    private static void PlaceDotAndRing(Image pointer, Image dot, Image ring, Vector3 hudPosition, float ringScale, Camera hudCamera, Aircraft? aircraft)
    {
        var iconLayer = pointer.transform.parent;
        if (iconLayer != null)
        {
            if (dot.transform.parent != iconLayer) dot.transform.SetParent(iconLayer, false);
            if (ring.transform.parent != iconLayer) ring.transform.SetParent(iconLayer, false);
        }

        // Keep the ring aligned with world up to stop it from rolling with the head.
        var up = aircraft != null ? aircraft.transform.InverseTransformDirection(Vector3.up) : hudCamera.transform.up;
        var towardMarker = hudPosition - hudCamera.transform.position;
        var rotation = towardMarker.sqrMagnitude > 1e-6f
            ? Quaternion.LookRotation(towardMarker, up)
            : Quaternion.identity;

        dot.transform.SetPositionAndRotation(hudPosition, rotation);
        ring.transform.SetPositionAndRotation(hudPosition, rotation);
        ring.transform.localScale = Vector3.one * ringScale;
    }

    [PatchPrefix(typeof(ObjectiveOverlay), nameof(ObjectiveOverlay.UpdateOverlay))]
    private static bool UpdateOverlay(ObjectiveOverlay __instance, MissionPosition.PositionResult result)
    {
        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (mainCamera == null || cockpitHudCamera == null)
            return true;

        var objectivePointer = ObjectivePointerField.GetValue(__instance) as Image;
        var objectiveDot = ObjectiveDotField.GetValue(__instance) as Image;
        var sizeIndicator = SizeIndicatorField.GetValue(__instance) as Image;
        var textNoOverlap = __instance.TextNoOverlap;
        var objectiveInfo = textNoOverlap?.Text;
        var pointerTail = PointerTailField.GetValue(__instance) as Transform;

        if (objectivePointer == null || objectiveDot == null || sizeIndicator == null || textNoOverlap == null || objectiveInfo == null || pointerTail == null)
            return true;

        HiddenField.SetValue(__instance, false);
        objectivePointer.enabled = true;
        objectiveInfo.enabled = true;

        var worldPosition = result.Position.ToLocalPosition();
        var isOffScreen = VrHudProjectionHelper.PinToScreenEdge(worldPosition, out var hudPosition, out var arrowAngle);
        var angleToTarget = Vector3.Angle(mainCamera.transform.forward, result.Direction);

        // Prefab roots can carry localScale.z == 0 (harmless on flat screen, causes shear/flat glyphs in VR perspective).
        EnsureNonZeroDepthScale(__instance.transform);
        EnsureNonZeroDepthScale(objectivePointer.transform);

        objectivePointer.transform.position = hudPosition;
        objectiveDot.transform.position = hudPosition;

        // Everything faces the viewer; the HUD canvas is fixed to the airframe so
        // unrotated icons turn edge-on as the head moves.
        var hudTransform = cockpitHudCamera.transform;
        var hudRotation = hudTransform.rotation;
        var hudLocalPosition = hudTransform.InverseTransformPoint(hudPosition);
        if (!isOffScreen)
            arrowAngle = Mathf.Atan2(hudLocalPosition.y, hudLocalPosition.x);
        objectivePointer.transform.rotation = hudRotation * Quaternion.Euler(0f, 0f, arrowAngle * Mathf.Rad2Deg - 90f);
        objectiveDot.transform.rotation = hudRotation;
        sizeIndicator.enabled = !isOffScreen;

        if (angleToTarget > 10f)
        {
            objectivePointer.enabled = true;
            objectiveDot.enabled = false;
            SetTextTarget(textNoOverlap, pointerTail.position, hudTransform);
        }
        else
        {
            objectivePointer.enabled = false;
            objectiveDot.enabled = true;
            SetTextTarget(textNoOverlap, objectiveDot.transform.position - hudTransform.up * 25f, hudTransform);
        }

        var range = result.Range.GetValueOrDefault();
        var invDistance = 1f / (result.Distance != 0f ? result.Distance : 0.01f);
        var sizeRangeFactor = range * 20f * invDistance - 0.5f;
        sizeIndicator.color = sizeIndicator.color.WithAlpha(Mathf.Clamp01(sizeRangeFactor));
        var playerAircraft = SceneSingleton<CombatHUD>.i != null ? SceneSingleton<CombatHUD>.i.aircraft : null;
        PlaceDotAndRing(objectivePointer, objectiveDot, sizeIndicator, hudPosition, 35f * range * invDistance, cockpitHudCamera, playerAircraft);

        var label = result.Objective?.SavedObjective.DisplayName ?? "Waypoint";
        objectiveInfo.text = $"{label} {UnitConverter.DistanceReading(result.Distance)}";
        objectiveInfo.fontSize = (int)PlayerSettings.overlayTextSize;

        return false;
    }

    // TextNoOverlap operates in 2D, so pass the target in HUD-camera-local XY.
    private static void SetTextTarget(TextNoOverlap textNoOverlap, Vector3 hudWorldPosition, Transform hudTransform)
    {
        textNoOverlap.SetTarget(hudTransform.InverseTransformPoint(hudWorldPosition));
    }

    // Vanilla's StopTextOverlap assigns a 2D Vector2 directly to Text.transform.position (zeroing Z).
    // In VR HUD space Z = 0 is the eye plane, so re-project each label back out to HudDistance,
    // rotate it to face the viewer, and ensure a non-zero Z scale so glyphs don't render as flat boxes.
    [PatchPostfix(typeof(ObjectiveOverlayManager), "StopTextOverlap")]
    private static void StopTextOverlap(ObjectiveOverlayManager __instance)
    {
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (cockpitHudCamera == null || OverlaysField.GetValue(__instance) is not List<ObjectiveOverlay> overlays)
            return;

        const float hudDistanceSquared = VrHudProjectionHelper.HudDistance * VrHudProjectionHelper.HudDistance;
        var hudTransform = cockpitHudCamera.transform;
        var hudRotation = hudTransform.rotation;
        foreach (var overlay in overlays)
        {
            var textNoOverlap = overlay != null ? overlay.TextNoOverlap : null;
            if (textNoOverlap?.Text == null)
                continue;

            var local = textNoOverlap.PreviousPosition;
            var depth = Mathf.Sqrt(Mathf.Max(1f, hudDistanceSquared - local.sqrMagnitude));
            var textTransform = textNoOverlap.Text.transform;
            textTransform.position = hudTransform.TransformPoint(new Vector3(local.x, local.y, depth));
            textTransform.rotation = hudRotation;
            EnsureNonZeroDepthScale(textTransform);
        }
    }

    private static void EnsureNonZeroDepthScale(Transform transform)
    {
        var scale = transform.localScale;
        if (scale.z == 0f)
            transform.localScale = new Vector3(scale.x, scale.y, 1f);
    }
}
