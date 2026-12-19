using NOVR.PatchHelper;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR.Patches.Misc;

public class CameraPatch
{
    [PatchPrefix(typeof(Camera), "set_fieldOfView")]
    private static bool PreventChangingFov(Camera __instance)
    {
        // Only block FOV changes on stereo/XR display cameras while XR is active;
        // render-texture / mono cameras (e.g. TargetCamera) must update fieldOfView
        // so Unity LODGroup & distance culling work properly.
        if (!XRSettings.enabled)
        {
            return true;
        }

        return __instance != null &&
               (__instance.targetTexture != null || __instance.stereoTargetEye == StereoTargetEyeMask.None);
    }
}
