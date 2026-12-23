using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using NOVR.VrCamera;

namespace NOVR.GameplayPatches;

// These cameras feed a flat render texture. URP ignores stereoTargetEye.
[HarmonyPatch(typeof(TargetCam), "Initialize")]
internal static class TargetCamStereoFix
{
    private static readonly AccessTools.FieldRef<TargetCam, Camera> CamField =
        AccessTools.FieldRefAccess<TargetCam, Camera>("cam");
    private static readonly AccessTools.FieldRef<TargetCam, Camera> UiCamField =
        AccessTools.FieldRefAccess<TargetCam, Camera>("UICam");

    internal static Camera? DisplayCamera(TargetCam? source) => source != null ? CamField(source) : null;

    [HarmonyPostfix]
    private static void Postfix(TargetCam __instance)
    {
        Configure(CamField(__instance), false);
        Configure(UiCamField(__instance), true);
    }

    private static void Configure(Camera camera, bool overlay)
    {
        if (camera == null) return;
        var data = camera.GetUniversalAdditionalCameraData();
        data.allowXRRendering = false;
        XrPerformanceController.RegisterDisplayCamera(camera, overlay);
    }
}
