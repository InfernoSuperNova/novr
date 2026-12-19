using System.Reflection;
using HarmonyLib;
using NOVR.VrUi;
using NuclearOption.PhysicalHUD;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR.Patches.HUD;

// Nuclear Option 0.35 defaults to Physical3D HUD, which disables the legacy HUD canvases and
// renders PhysicalHUDRoot.HUDOverlayCamera into a monoscopic 2D RenderTexture (HUD_UnifiedCore_RT)
// composited via URP RenderGraph. Force LegacyCanvas in VR so NOVR's stereo HUD works and no
// monoscopic offscreen HUD RenderTexture/camera pass is allocated or rendered.
internal static class HUDModeManagerPatch
{
    private static readonly FieldInfo? DefaultModeField =
        AccessTools.Field(typeof(HUDModeManager), "defaultMode");

    private static HUDModeManager? _latchedManager;
    private static bool _usePhysical3DHudForSession;
    private static bool _loggedSinglePassFallback;

    // Default to LegacyCanvas in VR unless the user opts into the experimental Physical 3D HUD (HUD 2.0)
    // AND HudLayerRendering.Active is true (Physical3D Layer 9 stereo rendering requires HudLayerRendering).
    // Latched per HUDModeManager instance in Awake; Unity's destroyed-object equality automatically
    // invalidates _latchedManager when the scene's HUDModeManager is destroyed.
    private static bool ShouldForceLegacyCanvas
    {
        get
        {
            if (!XRSettings.enabled)
                return false;

            if (!HudLayerRendering.Active)
                return true;

            var activeManager = SceneSingleton<HUDModeManager>.i;
            var usePhysical3D = activeManager != null && ReferenceEquals(_latchedManager, activeManager)
                ? _usePhysical3DHudForSession
                : ModConfiguration.Instance != null && ModConfiguration.Instance.UsePhysical3DHud.Value;
            return !usePhysical3D;
        }
    }

    [HarmonyPatch(typeof(HUDModeManager), "Awake")]
    private static class AwakePatch
    {
        [HarmonyPrefix]
        private static void Prefix(HUDModeManager __instance)
        {
            var requestedPhysical3D = ModConfiguration.Instance != null && ModConfiguration.Instance.UsePhysical3DHud.Value;
            if (XRSettings.enabled && requestedPhysical3D && !HudLayerRendering.Active)
            {
                if (!_loggedSinglePassFallback)
                {
                    _loggedSinglePassFallback = true;
                    Debug.LogWarning("[NOVR] UsePhysical3DHud is enabled, but HudLayerRendering is inactive (SinglePassHud=false or SPI stereo). Falling back to LegacyCanvas HUD.");
                }
                requestedPhysical3D = false;
            }

            _latchedManager = __instance;
            _usePhysical3DHudForSession = requestedPhysical3D;

            if (!ShouldForceLegacyCanvas)
            {
                // Restore saved HUDWeapons preference (e.g. 0 = 3D HUD) if an earlier LegacyCanvas
                // session remapped it in memory from 0 -> 1.
                if (PlayerPrefs.HasKey("HUDWeapons"))
                {
                    PlayerSettings.hudWeapons = PlayerPrefs.GetInt("HUDWeapons", 1);
                }
                return;
            }

            DefaultModeField?.SetValue(__instance, HUDMode.LegacyCanvas);
        }
    }

    [HarmonyPatch(typeof(HUDModeManager), nameof(HUDModeManager.SetMode))]
    private static class SetModePatch
    {
        [HarmonyPrefix]
        private static void Prefix(ref HUDMode newMode)
        {
            if (!ShouldForceLegacyCanvas) return;

            if (newMode == HUDMode.Physical3D)
            {
                newMode = HUDMode.LegacyCanvas;
            }
        }
    }

    [HarmonyPatch(typeof(HUDModeManager), "ApplyModeState")]
    private static class ApplyModeStatePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (!ShouldForceLegacyCanvas) return;

            if (RemapPhysicalHudWeapons())
            {
                // HUD apps read hudWeapons in RefreshSettings; let any already started pick it up.
                try
                {
                    PlayerSettings.OnApplyOptions.Invoke();
                }
                catch (System.Exception exception)
                {
                    Debug.LogWarning($"[NOVR] Refreshing HUD settings after HUD Weapons remap failed: {exception}");
                }
            }

            var physicalRoot = SceneSingleton<PhysicalHUDRoot>.i;
            if (physicalRoot == null) return;

            physicalRoot.SetHUDActive(false);
            if (physicalRoot.HUDOverlayCamera != null)
            {
                physicalRoot.HUDOverlayCamera.enabled = false;
            }
        }
    }

    // 0.35 turned PlayerSettings.hudWeapons into 0 = Physical 3D HUD, 1 = legacy HUD panel, 2 = off.
    // With LegacyCanvas forced, 0 hides the HUD's weapon status panel (CombatHUD.topRightPanel, which
    // only shows for 1) and nothing replaces it. Use 1 in memory while forcing, leaving the saved
    // preference alone so flat-screen play keeps the player's choice.
    private const int PhysicalHudWeapons = 0;
    private const int LegacyHudWeapons = 1;

    private static bool RemapPhysicalHudWeapons()
    {
        if (PlayerSettings.hudWeapons != PhysicalHudWeapons) return false;

        PlayerSettings.hudWeapons = LegacyHudWeapons;
        Debug.Log("[NOVR] HUD Weapons is set to the Physical 3D HUD, which NOVR turns off in VR; showing weapons on the legacy HUD instead.");
        return true;
    }

    [HarmonyPatch(typeof(PlayerSettings), nameof(PlayerSettings.LoadPrefs))]
    private static class LoadPrefsPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (ShouldForceLegacyCanvas)
            {
                RemapPhysicalHudWeapons();
            }
        }
    }

    // PhysicalHUDAppManager.Initialize runs even when HUDModeManager.IsPhysical3D is false,
    // subscribing PhysicalWeaponIndicator.OnChargeChanged to PowerSupply.onChargeChanged.
    // On inactive/uninitialized PhysicalHUD prefabs that triggers a per-FixedUpdate NRE in
    // PhysicalWeaponIndicator.Show -> Renderer.set_enabled. Skip initializing PhysicalHUDApps
    // while LegacyCanvas is forced and keep legacy HUDAppManager fallback active.
    [HarmonyPatch(typeof(PhysicalHUDAppManager), nameof(PhysicalHUDAppManager.Initialize))]
    private static class PhysicalHUDAppManagerInitializePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PhysicalHUDAppManager __instance)
        {
            if (!ShouldForceLegacyCanvas) return true;

            __instance.gameObject.SetActive(false);
            if (SceneSingleton<HUDAppManager>.i != null)
            {
                SceneSingleton<HUDAppManager>.i.EvaluateGranularFallback();
            }

            if (__instance.GetComponent<PhysicalHUDRoot>() == null)
            {
                Object.Destroy(__instance.gameObject);
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(PhysicalWeaponIndicator), nameof(PhysicalWeaponIndicator.Show))]
    private static class PhysicalWeaponIndicatorShowPatch
    {
        [HarmonyPrefix]
        private static bool Prefix() => !ShouldForceLegacyCanvas;
    }
}
