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

    
    
    
    [PatchPrefix(typeof(HUDBombingState), nameof(HUDBombingState.UpdateWeaponDisplay))]
    private static void PrepareDisplay(HUDBombingState __instance)
    {
        if (!APIBus.UsesVrHudProjection) return;
        __instance.transform.localPosition = Vector3.zero;
        __instance.transform.rotation = APIBus.CockpitHudCamera.transform.rotation;
    }

    [PatchPostfix(typeof(HUDBombingState), nameof(HUDBombingState.UpdateWeaponDisplay))]
    private static void UpdateWeaponDisplay(HUDBombingState __instance, Aircraft aircraft)
    {
        if (!APIBus.UsesVrHudProjection || APIBus.MainCamera == null || aircraft == null) return;
        UpdateCcrpDisplay(__instance, aircraft);
    }

    private static void UpdateCcrpDisplay(global::HUDBombingState state, Aircraft aircraft)
    {
        var alignmentBar = AlignmentBarRef(state);
        var ccrpCircle = CcrpCircleRef(state);
        var dropCountdown = DropCountdownRef(state);
        var ccrpFallTime = CcrpFallTimeRef(state);
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        // Stock activates the GameObject for CCRP. The Image can be disabled
        // by a previous projection, so keep checking while CCRP is active.
        if (alignmentBar == null || cockpitHudCamera == null || !alignmentBar.gameObject.activeInHierarchy)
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
            alignmentBar.enabled = false;
            return;
        }

        alignmentBar.transform.position = upperHudPosition;
        alignmentBar.transform.rotation = VrHudProjectionHelper.GetRotationAlongHudSegment(upperHudPosition, lowerHudPosition, cockpitHudCamera);
        alignmentBar.enabled = true;

        if (ccrpCircle != null)
            ccrpCircle.transform.rotation = cockpitHudCamera.transform.rotation;

        if (dropCountdown != null)
            dropCountdown.transform.rotation = cockpitHudCamera.transform.rotation;

        if (ccrpFallTime != null)
            ccrpFallTime.transform.rotation = cockpitHudCamera.transform.rotation;
    }

    // Stock applies its desktop camera rejection inside this method. This
    // postfix runs only when the game requests the CCIP display.
    [PatchPostfix(typeof(HUDBombingState), "UpdatePipperPosition")]
    private static void UpdateCcipDisplay(global::HUDBombingState __instance)
    {
        if (!APIBus.UsesVrHudProjection) return;
        var state = __instance;
        var ccipPipper = CcipPipperRef(state);
        var ccipLine = CcipLineRef(state);
        var ccipFallTime = CcipFallTimeRef(state);
        var velocityVector = SceneSingleton<FlightHud>.i?.velocityVector;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (ccipPipper == null || ccipLine == null || cockpitHudCamera == null)
            return;

        var ccipImpactPointSmoothed = CcipImpactPointSmoothedRef(state);
        var impactWorldPosition = ccipImpactPointSmoothed + Datum.origin.position;
        if (!VrHudProjectionHelper.TryProjectToCockpitHud(impactWorldPosition, out var pipperHudPosition))
        {
            ccipPipper.enabled = false;
            ccipLine.enabled = false;
            if (ccipFallTime != null) ccipFallTime.enabled = false;
            return;
        }

        ccipPipper.enabled = true;
        ccipPipper.transform.position = pipperHudPosition;
        ccipPipper.transform.rotation = cockpitHudCamera.transform.rotation;

        if (ccipFallTime != null)
            ccipFallTime.transform.rotation = cockpitHudCamera.transform.rotation;

        if (velocityVector == null || !velocityVector.isActiveAndEnabled)
        {
            ccipLine.enabled = false;
            return;
        }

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

        ccipLine.enabled = true;
        VrHudProjectionHelper.SetVerticalLine(ccipLine.transform, lineStart, lineEnd, cockpitHudCamera);
    }

}
