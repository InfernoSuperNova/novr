using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.XR.OpenXR;

namespace NOVR.Patches.VR;

/// <summary>
/// Ensures VR controller interaction profiles are registered with OpenXR before
/// the loader requests features. Without this, the OpenXR session won't bind an
/// interaction profile for the connected controllers, and no controller devices
/// will enumerate via any Unity API (InputDevices, Input System, InputTracking).
/// Delegates to <see cref="OpenXrControllerProfileBootstrap"/>, which also
/// registers the 'Haptic' and 'Pose' InputSystem layouts — without those, the
/// Input System cannot instantiate controller devices at all ("Cannot find
/// layout 'Haptic'") and applies each profile's required OpenXR extension
/// strings (Touch Plus/Pro).
/// </summary>
[HarmonyPatch]
public static class OpenXRInteractionProfilePatches
{
    [HarmonyPrefix]
    [HarmonyPatch(typeof(OpenXRLoaderBase), "RequestOpenXRFeatures")]
    private static void EnsureControllerProfiles()
    {
        try
        {
            OpenXrControllerProfileBootstrap.ConfigureSteamVrControllerProfiles();
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[NOVR] Failed to configure OpenXR controller profiles before feature request. Exception: {exception}");
        }
    }
}
