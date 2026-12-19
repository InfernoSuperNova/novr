using HarmonyLib;
using UnityEngine;

namespace NOVR.GameplayPatches;

// TargetCam (the in-cockpit "locked target" screen) renders to a plain RenderTexture and was
// never meant to render to the headset, but its prefab leaves Camera.stereoTargetEye = Both.
// Forcing it to None ensures a texture-target camera isn't flagged for stereo/XR rendering
// once NOVR enables global XR.
[HarmonyPatch(typeof(TargetCam), "Initialize")]
internal static class TargetCamStereoFix
{
      private static readonly AccessTools.FieldRef<TargetCam, Camera> CamField =
                AccessTools.FieldRefAccess<TargetCam, Camera>("cam");

      private static readonly AccessTools.FieldRef<TargetCam, Camera> UiCamField =
                AccessTools.FieldRefAccess<TargetCam, Camera>("UICam");

      [HarmonyPostfix]
      private static void Postfix(TargetCam __instance)
      {
                var cam = CamField(__instance);
                if (cam != null)
                {
                              cam.stereoTargetEye = StereoTargetEyeMask.None;
                }

                var uiCam = UiCamField(__instance);
                if (uiCam != null)
                {
                              uiCam.stereoTargetEye = StereoTargetEyeMask.None;
                }
      }
}
