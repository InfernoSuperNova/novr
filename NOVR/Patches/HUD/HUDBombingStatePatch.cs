using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.HarmonyPatches;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD;

internal static class HUDBombingStatePatch
{
    private static readonly AccessTools.FieldRef<HUDBombingState, Image> AlignmentBarRef =
        AccessTools.FieldRefAccess<HUDBombingState, Image>("alignmentBar");
    private static readonly AccessTools.FieldRef<HUDBombingState, Image> CcipPipperRef =
        AccessTools.FieldRefAccess<HUDBombingState, Image>("ccipPipper");
    private static readonly AccessTools.FieldRef<HUDBombingState, Image> CcipLineRef =
        AccessTools.FieldRefAccess<HUDBombingState, Image>("ccipLine");
    private static readonly AccessTools.FieldRef<HUDBombingState, TextMeshProUGUI> CcipFallTimeRef =
        AccessTools.FieldRefAccess<HUDBombingState, TextMeshProUGUI>("ccipFallTime");
    private static readonly AccessTools.FieldRef<HUDBombingState, TextMeshProUGUI> CcrpFallTimeRef =
        AccessTools.FieldRefAccess<HUDBombingState, TextMeshProUGUI>("ccrpFallTime");
    private static readonly AccessTools.FieldRef<HUDBombingState, TextMeshProUGUI> DropCountdownRef =
        AccessTools.FieldRefAccess<HUDBombingState, TextMeshProUGUI>("dropCountdown");
    private static readonly AccessTools.FieldRef<HUDBombingState, Image> CcrpCircleRef =
        AccessTools.FieldRefAccess<HUDBombingState, Image>("ccrpCircle");
    private static readonly AccessTools.FieldRef<HUDBombingState, GlobalPosition> AverageTargetPositionRef =
        AccessTools.FieldRefAccess<HUDBombingState, GlobalPosition>("averageTargetPosition");
    private static readonly AccessTools.FieldRef<HUDBombingState, Vector3> CcipImpactPointSmoothedRef =
        AccessTools.FieldRefAccess<HUDBombingState, Vector3>("ccipImpactPointSmoothed");

    
    
    
    [PatchPostfix(typeof(HUDBombingState), nameof(HUDBombingState.UpdateWeaponDisplay))]
    private static void UpdateWeaponDisplay(HUDBombingState __instance, Aircraft aircraft)
    {
        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (mainCamera == null || cockpitHudCamera == null || aircraft == null)
            return;

        __instance.transform.localPosition = Vector3.zero;
        __instance.transform.rotation = cockpitHudCamera.transform.rotation;

        UpdateCcrpDisplay(__instance, aircraft);
        UpdateCcipDisplay(__instance);
    }

    private static void UpdateCcrpDisplay(global::HUDBombingState state, Aircraft aircraft)
    {
        var alignmentBar = AlignmentBarRef(state);
        var ccrpCircle = CcrpCircleRef(state);
        var dropCountdown = DropCountdownRef(state);
        var ccrpFallTime = CcrpFallTimeRef(state);
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (alignmentBar == null || cockpitHudCamera == null || !alignmentBar.gameObject.activeSelf)
            return;

        var averageTargetPosition = AverageTargetPositionRef(state);
        var targetDelta = averageTargetPosition - aircraft.GlobalPosition();
        var horizontalTargetDelta = new Vector3(targetDelta.x, 0.0f, targetDelta.z);
        var verticalOffset = -targetDelta.y + Vector3.Project(horizontalTargetDelta, aircraft.transform.forward).y;
        var upperWorldPosition = averageTargetPosition.ToLocalPosition() + Vector3.up * verticalOffset;
        var lowerWorldPosition = averageTargetPosition.ToLocalPosition() + Vector3.up * verticalOffset * 0.9f;

        if (!VrHudProjectionHelper.TryProjectToCockpitHud(upperWorldPosition, out var upperHudPosition) ||
            !VrHudProjectionHelper.TryProjectToCockpitHud(lowerWorldPosition, out var lowerHudPosition))
        {
            alignmentBar.gameObject.SetActive(false);
            return;
        }

        alignmentBar.transform.position = upperHudPosition;
        alignmentBar.transform.rotation = VrHudProjectionHelper.GetRotationAlongHudSegment(upperHudPosition, lowerHudPosition, cockpitHudCamera);

        if (ccrpCircle != null)
            ccrpCircle.transform.rotation = cockpitHudCamera.transform.rotation;

        if (dropCountdown != null)
            dropCountdown.transform.rotation = cockpitHudCamera.transform.rotation;

        if (ccrpFallTime != null)
            ccrpFallTime.transform.rotation = cockpitHudCamera.transform.rotation;
    }

    private static void UpdateCcipDisplay(global::HUDBombingState state)
    {
        var ccipPipper = CcipPipperRef(state);
        var ccipLine = CcipLineRef(state);
        var ccipFallTime = CcipFallTimeRef(state);
        var velocityVector = SceneSingleton<FlightHud>.i.velocityVector;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (ccipPipper == null || ccipLine == null || cockpitHudCamera == null || velocityVector == null || !ccipPipper.enabled)
            return;

        var ccipImpactPointSmoothed = CcipImpactPointSmoothedRef(state);
        var impactWorldPosition = ccipImpactPointSmoothed + Datum.origin.position;
        if (!VrHudProjectionHelper.TryProjectToCockpitHud(impactWorldPosition, out var pipperHudPosition))
        {
            ccipPipper.enabled = false;
            ccipLine.enabled = false;
            return;
        }

        ccipPipper.transform.position = pipperHudPosition;
        ccipPipper.transform.rotation = cockpitHudCamera.transform.rotation;

        var velocityHudPosition = velocityVector.transform.position;
        var lineDirection = velocityHudPosition - pipperHudPosition;
        if (lineDirection.sqrMagnitude <= Mathf.Epsilon)
        {
            ccipLine.enabled = false;
            return;
        }

        var normalizedLineDirection = lineDirection.normalized;
        var lineStart = pipperHudPosition + normalizedLineDirection * VrHudProjectionHelper.ReferencePixelsToHudDistance(22.0f);
        var lineEnd = velocityHudPosition - normalizedLineDirection * VrHudProjectionHelper.ReferencePixelsToHudDistance(8.0f);
        var lineVector = lineEnd - lineStart;
        if (Vector3.Dot(lineDirection, lineVector) < 0.0f)
        {
            ccipLine.enabled = false;
            return;
        }

        VrHudProjectionHelper.SetVerticalLine(ccipLine.transform, lineStart, lineEnd, cockpitHudCamera);

        if (ccipFallTime != null)
            ccipFallTime.transform.rotation = cockpitHudCamera.transform.rotation;
    }

}
