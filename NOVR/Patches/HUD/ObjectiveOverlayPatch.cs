using System.Collections.Generic;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.HarmonyPatches;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD;

internal static class ObjectiveOverlayPatch
{
    private const float LabelOffsetBelowDot = 25f;
    private const float OverlapSeparationDistance = 30f;

    private static readonly AccessTools.FieldRef<ObjectiveOverlay, Image> ObjectivePointerRef =
        AccessTools.FieldRefAccess<ObjectiveOverlay, Image>("objectivePointer");
    private static readonly AccessTools.FieldRef<ObjectiveOverlay, Image> ObjectiveDotRef =
        AccessTools.FieldRefAccess<ObjectiveOverlay, Image>("objectiveDot");
    private static readonly AccessTools.FieldRef<ObjectiveOverlay, Image> SizeIndicatorRef =
        AccessTools.FieldRefAccess<ObjectiveOverlay, Image>("sizeIndicator");
    private static readonly AccessTools.FieldRef<ObjectiveOverlay, bool> HiddenRef =
        AccessTools.FieldRefAccess<ObjectiveOverlay, bool>("hidden");
    private static readonly AccessTools.FieldRef<ObjectiveOverlayManager, List<ObjectiveOverlay>> OverlaysRef =
        AccessTools.FieldRefAccess<ObjectiveOverlayManager, List<ObjectiveOverlay>>("overlays");

    [PatchPrefix(typeof(ObjectiveOverlay), nameof(ObjectiveOverlay.UpdateOverlay))]
    private static bool UpdateOverlay(ObjectiveOverlay __instance, MissionPosition.PositionResult result)
    {
        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (mainCamera == null || cockpitHudCamera == null)
            return true;

        var objectivePointer = ObjectivePointerRef(__instance);
        var objectiveDot = ObjectiveDotRef(__instance);
        var sizeIndicator = SizeIndicatorRef(__instance);
        var textNoOverlap = __instance.TextNoOverlap;
        var objectiveInfo = textNoOverlap?.Text;

        if (objectivePointer == null || objectiveDot == null || sizeIndicator == null || textNoOverlap == null || objectiveInfo == null)
            return true;

        HiddenRef(__instance) = false;

        // Anchor each objective to its true 3D world direction on the HUD sphere rather than
        // pinning off-axis objectives onto a ring in front of the pilot's view.
        var worldPosition = result.Position.ToLocalPosition();
        var mainCameraLocal = mainCamera.transform.InverseTransformPoint(worldPosition);
        if (mainCameraLocal.sqrMagnitude <= Mathf.Epsilon)
            mainCameraLocal = Vector3.forward;

        var hudTransform = cockpitHudCamera.transform;
        var hudDirection = hudTransform.TransformDirection(mainCameraLocal.normalized);
        var hudPosition = hudTransform.position + hudDirection * VrHudProjectionHelper.HudDistance;
        var facingRotation = SafeLookRotation(hudDirection, hudTransform.up, hudTransform.forward, hudTransform.right);
        var labelUp = facingRotation * Vector3.up;

        // Prefab roots can carry localScale.z == 0 (harmless on flat screen, causes shear/flat glyphs in VR perspective).
        EnsureNonZeroDepthScale(__instance.transform);
        EnsureNonZeroDepthScale(objectiveDot.transform);
        EnsureNonZeroDepthScale(sizeIndicator.transform);

        objectivePointer.enabled = false;
        objectivePointer.transform.position = hudPosition;
        objectivePointer.transform.rotation = facingRotation;

        objectiveDot.enabled = true;
        objectiveDot.transform.position = hudPosition;
        objectiveDot.transform.rotation = facingRotation;

        var range = result.Range.GetValueOrDefault();
        var invDistance = 1f / (result.Distance != 0f ? result.Distance : 0.01f);
        sizeIndicator.enabled = true;
        sizeIndicator.transform.position = hudPosition;
        sizeIndicator.transform.rotation = facingRotation;
        sizeIndicator.transform.localScale = Vector3.one * (35f * range * invDistance);
        var sizeRangeFactor = range * 20f * invDistance - 0.5f;
        sizeIndicator.color = sizeIndicator.color.WithAlpha(Mathf.Clamp01(sizeRangeFactor));

        var textTransform = objectiveInfo.transform;
        var labelPosition = hudPosition - labelUp * LabelOffsetBelowDot;
        objectiveInfo.enabled = true;
        textTransform.position = labelPosition;
        textTransform.rotation = facingRotation;
        EnsureNonZeroDepthScale(textTransform);

        var label = result.Objective?.SavedObjective.DisplayName ?? "Waypoint";
        objectiveInfo.text = $"{label} {UnitConverter.DistanceReading(result.Distance)}";
        objectiveInfo.fontSize = (int)PlayerSettings.overlayTextSize;

        return false;
    }

    // Vanilla StopTextOverlap operates in 2D screen space and overwrites Text.transform.position
    // with a Vector2 (zeroing Z and dragging/flipping behind-the-viewer labels into the front view).
    // Replace it with a minimal 3D-space separation pass that preserves each label's true world direction.
    [PatchPrefix(typeof(ObjectiveOverlayManager), "StopTextOverlap")]
    private static bool StopTextOverlap(ObjectiveOverlayManager __instance)
    {
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (cockpitHudCamera == null)
            return false;

        var overlays = OverlaysRef(__instance);
        if (overlays == null || overlays.Count < 2)
            return false;

        var hudTransform = cockpitHudCamera.transform;
        var hudOrigin = hudTransform.position;
        var hudUp = hudTransform.up;
        var hudForward = hudTransform.forward;
        var hudRight = hudTransform.right;
        const float thresholdSq = OverlapSeparationDistance * OverlapSeparationDistance;

        for (var i = 0; i < overlays.Count; i++)
        {
            var first = overlays[i];
            if (first == null || HiddenRef(first))
                continue;

            var firstText = first.TextNoOverlap?.Text;
            if (firstText == null || !firstText.enabled)
                continue;

            var firstPos = firstText.transform.position;
            for (var j = i + 1; j < overlays.Count; j++)
            {
                var second = overlays[j];
                if (second == null || HiddenRef(second))
                    continue;

                var secondText = second.TextNoOverlap?.Text;
                if (secondText == null || !secondText.enabled)
                    continue;

                var secondPos = secondText.transform.position;
                if ((secondPos - firstPos).sqrMagnitude >= thresholdSq)
                    continue;

                var dir = (secondPos - hudOrigin).normalized;
                if (dir.sqrMagnitude <= Mathf.Epsilon)
                    continue;

                var facing = SafeLookRotation(dir, hudUp, hudForward, hudRight);
                var nudged = secondPos - (facing * Vector3.up) * OverlapSeparationDistance;
                secondText.transform.position = hudOrigin + (nudged - hudOrigin).normalized * VrHudProjectionHelper.HudDistance;
                secondText.transform.rotation = facing;
            }
        }

        return false;
    }

    private static Quaternion SafeLookRotation(Vector3 forward, Vector3 preferredUp, Vector3 fallbackForward, Vector3 fallbackRight)
    {
        var up = preferredUp;
        if (Mathf.Abs(Vector3.Dot(forward, up)) > 0.99f)
        {
            up = Mathf.Abs(Vector3.Dot(forward, fallbackForward)) > 0.99f ? fallbackRight : fallbackForward;
        }

        return Quaternion.LookRotation(forward, up);
    }

    private static void EnsureNonZeroDepthScale(Transform transform)
    {
        var scale = transform.localScale;
        if (scale.z == 0f)
            transform.localScale = new Vector3(scale.x, scale.y, 1f);
    }
}
