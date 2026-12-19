using HarmonyLib;
using NOVR.PatchHelper;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.HUD;

internal static class HUDTurretCrosshairPatch
{
    private static readonly AccessTools.FieldRef<HUDTurretCrosshair, Turret> TurretRef =
        AccessTools.FieldRefAccess<HUDTurretCrosshair, Turret>("turret");
    private static readonly AccessTools.FieldRef<HUDTurretCrosshair, Image> CircleRef =
        AccessTools.FieldRefAccess<HUDTurretCrosshair, Image>("circle");
    private static readonly AccessTools.FieldRef<HUDTurretCrosshair, Image> ReadinessCircleRef =
        AccessTools.FieldRefAccess<HUDTurretCrosshair, Image>("readinessCircle");
    private static readonly AccessTools.FieldRef<HUDTurretCrosshair, Image> CrosshairRef =
        AccessTools.FieldRefAccess<HUDTurretCrosshair, Image>("crosshair");
    private static readonly AccessTools.FieldRef<HUDTurretCrosshair, Gun> GunRef =
        AccessTools.FieldRefAccess<HUDTurretCrosshair, Gun>("gun");

    [PatchPrefix(typeof(HUDTurretCrosshair), "Refresh")]
    private static bool Refresh(HUDTurretCrosshair __instance, ref Camera mainCamera, out Vector3 crosshairPosition)
    {
        var turret = TurretRef(__instance);
        var circle = CircleRef(__instance);
        var readinessCircle = ReadinessCircleRef(__instance);
        var crosshair = CrosshairRef(__instance);
        var gun = GunRef(__instance);
        
        
        var direction = turret.GetDirection().normalized;
        var onTarget = turret.IsOnTarget();
        

        var crosshairDirection = APIBus.MainCamera.transform.InverseTransformDirection(direction);
        crosshairDirection = APIBus.CockpitHudCamera.transform.TransformDirection(crosshairDirection);
        
        crosshairPosition = crosshairDirection * 1000f;
        crosshair.gameObject.transform.position = crosshairPosition;
        crosshair.gameObject.transform.rotation = Quaternion.LookRotation(crosshairDirection);
        crosshair.enabled = true;

        if (gun != null)
        {
            float reloadProgress = gun.GetReloadProgress();
            if ((double) reloadProgress > 0.0)
            {
                if (!readinessCircle.enabled)
                {
                    readinessCircle.enabled = true;
                    crosshair.color = Color.red + Color.green * 0.5f;
                }
                readinessCircle.fillAmount = reloadProgress;
            }
            else if (readinessCircle.enabled)
            {
                readinessCircle.enabled = false;
                crosshair.color = Color.green;
            }
            circle.enabled = onTarget && (double) reloadProgress <= 0.0;
        }
        else
            circle.enabled = onTarget;
        
        return false;
    }
}