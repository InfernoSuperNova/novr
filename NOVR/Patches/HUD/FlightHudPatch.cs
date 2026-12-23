using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi.SpecialBehavior;
using UnityEngine;

namespace NOVR.Patches.HUD;

internal static class FlightHudPatch
{
    private const float HudDistance = 1000.0f;
    private const float VelocityVectorProjectionDistance = 1000.0f;
    private static readonly AccessTools.FieldRef<global::FlightHud, Transform> CockpitTransformRef =
        AccessTools.FieldRefAccess<global::FlightHud, Transform>("cockpitTransform");

    
    // Keep the stock controller in charge of the actual angle, icon, input and fade-in.
    // Refresh its inactivity timer only for VR gauges pinned by the user.
    [PatchPrefix(typeof(NozzleGauge), nameof(NozzleGauge.Refresh))]
    private static void NozzleVisibility(ref float ___lastChange)
    {
        if (APIBus.UsesVrHudProjection && HudLayouts.Active.items[(int)Instrument.Nozzle].keepVisible)
            ___lastChange = Time.timeSinceLevelLoad;
    }

    [PatchPrefix(typeof(WingAngleGauge), nameof(WingAngleGauge.Refresh))]
    private static void WingVisibility(WingAngleGauge __instance, ref float ___lastChange)
    {
        if (!APIBus.UsesVrHudProjection) return;
        var id = __instance.name == "swingWingGauge" ? Instrument.WingSweep : Instrument.WingTilt;
        if (HudLayouts.Active.items[(int)id].keepVisible) ___lastChange = Time.timeSinceLevelLoad;
    }

    // The legacy blink disables both the image and its own HUDApp. The manager
    // skips disabled apps, so keep the controller running like PhysicalGearIndicator.
    [PatchPostfix(typeof(GearIndicator), "Refresh")]
    private static void KeepGearIndicatorUpdating(GearIndicator __instance, Aircraft ___aircraft)
    {
        if (!__instance.enabled && APIBus.UsesVrHudProjection &&
            ___aircraft.gearState is LandingGear.GearState.Extending or LandingGear.GearState.Retracting)
            __instance.enabled = true;
    }

    [PatchPostfix(typeof(FlightHud), "Update")]
    private static void Update(FlightHud __instance)
    {
        if (APIBus.UsesVrHudProjection && __instance.TryGetComponent<NOVRFlightHudBehavior>(out var vrHud))
            vrHud.PlaceAircraftHud(APIBus.CockpitHudCamera.transform.position);

        var velocityVector = __instance.velocityVector;
        if (velocityVector == null)
            return;

        var cockpitTransform = CockpitTransformRef(__instance);
        // 0.35 removed FlightHud.cockpitRB; the game now reads aircraft.cockpit.rb directly.
        // Explicit Unity null checks: ?. skips UnityEngine.Object's destroyed-object check.
        var aircraft = __instance.CurrentAircraft;
        if (aircraft == null || aircraft.cockpit == null)
            return;

        var cockpitRb = aircraft.cockpit.rb;
        if (cockpitTransform == null || cockpitRb == null)
            return;

        var velocity = cockpitRb.linearVelocity;
        velocityVector.gameObject.SetActive(velocity.magnitude > 10.0f);
        if (!velocityVector.gameObject.activeSelf)
            return;

        var mainCamera = APIBus.MainCamera;
        var cockpitHudCamera = APIBus.CockpitHudCamera;
        if (mainCamera == null || cockpitHudCamera == null)
            return;

        var velocityWorldPosition = cockpitTransform.position + velocity * VelocityVectorProjectionDistance;
        var mainCameraLocalPosition = mainCamera.transform.InverseTransformPoint(velocityWorldPosition);
        if (mainCameraLocalPosition.z <= 0.0f)
        {
            velocityVector.enabled = false;
            return;
        }

        velocityVector.enabled = true;
        velocityVector.transform.position = cockpitHudCamera.transform.position + cockpitHudCamera.transform.TransformDirection(mainCameraLocalPosition).normalized * HudDistance;
        velocityVector.transform.forward = cockpitHudCamera.transform.forward;
    }
}
