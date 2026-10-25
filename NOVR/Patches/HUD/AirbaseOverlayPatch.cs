using System;
using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.HarmonyPatches;
using NuclearOption.PhysicalHUD;
using UnityEngine;

namespace NOVR.Patches.HUD;

internal static class AirbaseOverlayPatch
{
    private static readonly FieldInfo AirbaseMarkerField = AccessTools.Field(typeof(global::AirbaseOverlay), "airbaseMarker");
    private static readonly FieldInfo AirbaseLabelField = AccessTools.Field(typeof(global::AirbaseOverlay), "airbaseLabel");
    private static readonly FieldInfo NearestAirbaseField = AccessTools.Field(typeof(global::AirbaseOverlay), "nearestAirbase");
    private static readonly FieldInfo RunwayUsageField = AccessTools.Field(typeof(global::AirbaseOverlay), "runwayUsage");
    private static readonly FieldInfo LandingField = AccessTools.Field(typeof(global::AirbaseOverlay), "landing");
    private static readonly FieldInfo TaxiingToRunwayField = AccessTools.Field(typeof(global::AirbaseOverlay), "taxiingToRunway");
    private static readonly FieldInfo ReachedRunwayField = AccessTools.Field(typeof(global::AirbaseOverlay), "reachedRunway");
    private static readonly FieldInfo RunwayBordersField = AccessTools.Field(typeof(global::AirbaseOverlay), "runwayBorders");
    private static readonly FieldInfo GlideslopeField = AccessTools.Field(typeof(global::AirbaseOverlay), "glideslope");
    private static readonly FieldInfo GlideslopeAimPointField = AccessTools.Field(typeof(global::AirbaseOverlay), "glideslopeAimPoint");

    [PatchPostfix(typeof(AirbaseOverlay), "LateUpdate")]
    private static void LateUpdate(AirbaseOverlay __instance)
    {
        var aircraft = SceneSingleton<CombatHUD>.i.aircraft;
        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (aircraft == null || mainCamera == null || cockpitHudCamera == null)
            return;

        if (SceneSingleton<HUDModeManager>.i != null && SceneSingleton<HUDModeManager>.i.IsPhysical3D)
            return;

        __instance.transform.rotation = cockpitHudCamera.transform.rotation;
            
        UpdateAirbaseMarker(__instance, aircraft);
        UpdateRunwayBorders(__instance);
        UpdateGlideslope(__instance, aircraft);
    }

    private static void UpdateAirbaseMarker(AirbaseOverlay overlay, Aircraft aircraft)
    {
        var airbaseMarker = AirbaseMarkerField.GetValue(overlay) as Behaviour;
        var airbaseLabel = AirbaseLabelField.GetValue(overlay) as Behaviour;
        var nearestAirbase = (Airbase)NearestAirbaseField.GetValue(overlay);
        var runwayUsage = GetRunwayUsage(overlay);
        var landing = (bool)LandingField.GetValue(overlay);
        var taxiingToRunway = (bool)TaxiingToRunwayField.GetValue(overlay);
        var reachedRunway = (bool)ReachedRunwayField.GetValue(overlay);
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (airbaseMarker == null || airbaseLabel == null || nearestAirbase == null || cockpitHudCamera == null || !airbaseMarker.enabled)
            return;

        if (landing || aircraft.radarAlt < 1.0f && !taxiingToRunway)
            return;

        var markerWorldPosition = nearestAirbase.center.position;
        if (!aircraft.pilots[0].flightInfo.HasTakenOff)
        {
            if (!taxiingToRunway || reachedRunway || !runwayUsage.HasValue)
                return;

            markerWorldPosition = runwayUsage.Value.GetStart().position;
        }

        if (VrHudProjectionHelper.PinToScreenEdge(markerWorldPosition, out var markerHudPosition))
        {
            airbaseMarker.transform.position = markerHudPosition;
            airbaseLabel.transform.position = markerHudPosition - markerHudPosition.normalized * 50.0f;
        }
        else
        {
            airbaseMarker.transform.position = markerHudPosition;
            airbaseLabel.transform.position = markerHudPosition - Vector3.up * 20.0f;
        }

        var rotation = Quaternion.LookRotation(airbaseMarker.transform.position - cockpitHudCamera.transform.position);
        
        airbaseMarker.transform.rotation = rotation;
        airbaseLabel.transform.rotation = rotation;
    }

    private static void UpdateRunwayBorders(global::AirbaseOverlay overlay)
    {
        var runwayUsage = GetRunwayUsage(overlay);
        var landing = (bool)LandingField.GetValue(overlay);
        var runwayBorders = GetBehaviours(RunwayBordersField.GetValue(overlay));
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (!landing || !runwayUsage.HasValue || runwayBorders == null || runwayBorders.Length < 4 || cockpitHudCamera == null)
            return;

        var runway = runwayUsage.Value.Runway;
        if (runway == null)
            return;

        var width = runway.GetWidth();
        var start = runway.Start;
        var end = runway.End;
        var corners = new[]
        {
            start.position - 0.5f * width * start.right,
            start.position + 0.5f * width * start.right,
            end.position + 0.5f * width * end.right,
            end.position - 0.5f * width * end.right
        };

        var hudCorners = new Vector3[4];
        for (var i = 0; i < corners.Length; i++)
        {
            if (!VrHudProjectionHelper.TryProjectToCockpitHud(corners[i], out hudCorners[i]))
            {
                SetRunwayBordersEnabled(runwayBorders, false);
                return;
            }
        }

        SetRunwayBordersEnabled(runwayBorders, true);
        for (var i = 0; i < runwayBorders.Length && i < 4; i++)
        {
            var nextIndex = (i + 1) % 4;
            if (runwayBorders[i] != null)
                VrHudProjectionHelper.SetVerticalLine(runwayBorders[i].transform, hudCorners[i], hudCorners[nextIndex], cockpitHudCamera);
        }
    }

    private static void UpdateGlideslope(global::AirbaseOverlay overlay, Aircraft aircraft)
    {
        var runwayUsage = GetRunwayUsage(overlay);
        var glideslope = GlideslopeField.GetValue(overlay) as Behaviour;
        var glideslopeAimPoint = GlideslopeAimPointField.GetValue(overlay) as Behaviour;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (glideslope == null || glideslopeAimPoint == null || cockpitHudCamera == null)
            return;

        // Mirror vanilla's visibility rules instead of trusting glideslope.enabled, which
        // vanilla computes from a flat-screen projection that does not match the VR HUD.
        if (!runwayUsage.HasValue || runwayUsage.Value.Runway == null || !aircraft.gearDeployed || aircraft.radarAlt < 1.0f)
        {
            glideslope.enabled = false;
            glideslopeAimPoint.enabled = false;
            return;
        }

        // Anchor on the touchdown point near the approach end (matching vanilla DrawGlideslope).
        var touchdownPosition = runwayUsage.Value.GetTouchdownPoint().ToLocalPosition();
        var distanceToTouchdown = FastMath.Distance(aircraft.transform.position, touchdownPosition);
        var runwayVelocity = runwayUsage.Value.Runway.GetVelocity();
        var closingSpeed = Vector3.Dot(aircraft.rb.linearVelocity - runwayVelocity, (touchdownPosition - aircraft.transform.position).normalized);
        var timeToTouchdown = closingSpeed != 0f ? distanceToTouchdown / closingSpeed : 0f;
        var aimPointWorldPosition = runwayUsage.Value.GetGlideslopeAimpoint(
            aircraft,
            distanceToTouchdown * 0.9f,
            timeToTouchdown * 0.9f);

        if (!VrHudProjectionHelper.TryProjectToCockpitHud(touchdownPosition, out var touchdownHudPosition) ||
            !VrHudProjectionHelper.TryProjectToCockpitHud(aimPointWorldPosition, out var aimPointHudPosition))
        {
            glideslope.enabled = false;
            glideslopeAimPoint.enabled = false;
            return;
        }

        glideslope.enabled = true;
        glideslopeAimPoint.enabled = true;
        VrHudProjectionHelper.SetVerticalLine(glideslope.transform, touchdownHudPosition, aimPointHudPosition, cockpitHudCamera, -8.0f);
        glideslopeAimPoint.transform.position = aimPointHudPosition;
        glideslopeAimPoint.transform.rotation = cockpitHudCamera.transform.rotation;
    }

    private static Airbase.Runway.RunwayUsage? GetRunwayUsage(global::AirbaseOverlay overlay) =>
        (Airbase.Runway.RunwayUsage?)RunwayUsageField.GetValue(overlay);

    private static Behaviour[]? GetBehaviours(object? value)
    {
        if (value is not Array array)
            return null;

        var behaviours = new Behaviour[array.Length];
        for (var i = 0; i < array.Length; i++)
            behaviours[i] = array.GetValue(i) as Behaviour;
        return behaviours;
    }

    private static void SetRunwayBordersEnabled(Behaviour[] runwayBorders, bool enabled)
    {
        foreach (var runwayBorder in runwayBorders)
        {
            if (runwayBorder != null)
                runwayBorder.enabled = enabled;
        }
    }

}
