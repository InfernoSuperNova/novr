using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Patches.UI;

// LoadoutSelector.ShowHardpoints recreates WeaponSelector rows (which embed CargoManagerUI)
// on every aircraft switch after AircraftSelectionMenu.Initialize, and CargoManagerUI.DisplayCargo
// dynamically spawns cargoDisplayPrefab items inside cargoSpaceBounds. Adopt these dynamic
// subtrees onto the VR UI layer, replace stencil Masks with RectMask2D, and hide WeaponSelector's
// dropdownText ("Custom Cargo") while cargoButton ("Manage Cargo") is active so they don't overlap.
internal static class CargoManagerPatch
{
    private static readonly FieldInfo? BackgroundTransformField =
        AccessTools.Field(typeof(LoadoutSelector), "backgroundTransform");
    private static readonly FieldInfo? CargoSpaceBoundsField =
        AccessTools.Field(typeof(CargoManagerUI), "cargoSpaceBounds");
    private static readonly FieldInfo? DropdownTextField =
        AccessTools.Field(typeof(WeaponSelector), "dropdownText");
    private static readonly FieldInfo? CargoButtonField =
        AccessTools.Field(typeof(WeaponSelector), "cargoButton");

    [PatchPostfix(typeof(LoadoutSelector), nameof(LoadoutSelector.ShowHardpoints))]
    private static void ShowHardpointsPostfix(LoadoutSelector __instance)
    {
        if (__instance == null)
            return;

        var target = BackgroundTransformField?.GetValue(__instance) as Transform ?? __instance.transform;
        if (!AdoptIfWorldSpace(target))
            return;

        foreach (var selector in target.GetComponentsInChildren<WeaponSelector>(true))
            SyncDropdownTextVisibility(selector);
    }

    // In world-space VR UI, WeaponSelector.dropdownText ("Custom Cargo") bleeds through
    // cargoButton's opaque Image ("Manage Cargo"). Hide dropdownText while cargoButton is active.
    [PatchPostfix(typeof(WeaponSelector), nameof(WeaponSelector.ShowCargoButton))]
    private static void ShowCargoButtonPostfix(WeaponSelector __instance)
    {
        SyncDropdownTextVisibility(__instance);
    }

    [PatchPostfix(typeof(CargoManagerUI), nameof(CargoManagerUI.Initialize))]
    private static void InitializePostfix(CargoManagerUI __instance)
    {
        if (__instance == null)
            return;

        AdoptIfWorldSpace(__instance.transform);
    }

    [PatchPostfix(typeof(CargoManagerUI), nameof(CargoManagerUI.DisplayCargo))]
    private static void DisplayCargoPostfix(CargoManagerUI __instance)
    {
        if (__instance == null)
            return;

        var boundsImage = CargoSpaceBoundsField?.GetValue(__instance) as Image;
        var target = boundsImage != null ? boundsImage.transform : __instance.transform;
        AdoptIfWorldSpace(target);
    }

    private static bool IsUnderWorldSpaceCanvas(Transform? target)
    {
        if (target == null)
            return false;

        var canvas = target.GetComponentInParent<Canvas>(true);
        return canvas != null && canvas.renderMode == RenderMode.WorldSpace;
    }

    private static bool AdoptIfWorldSpace(Transform? target)
    {
        if (target == null || !IsUnderWorldSpaceCanvas(target))
            return false;

        LayerHelper.SetLayerRecursive(target, LayerHelper.GetVrUiLayer());
        MaskHelper.ReplaceStencilMasksWithRectMasks(target);
        return true;
    }

    private static void SyncDropdownTextVisibility(WeaponSelector selector)
    {
        if (selector == null || !IsUnderWorldSpaceCanvas(selector.transform))
            return;

        var dropdownText = DropdownTextField?.GetValue(selector) as TMP_Text;
        var cargoButton = CargoButtonField?.GetValue(selector) as Button;
        if (dropdownText == null || cargoButton == null)
            return;

        dropdownText.enabled = !cargoButton.gameObject.activeSelf;
    }
}
