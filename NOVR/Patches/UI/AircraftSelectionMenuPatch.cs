using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using TMPro;
using UnityEngine;

namespace NOVR.Patches.UI;

// SelectionMenu(Clone) and its dynamically populated submenus (ContributeToFaction's
// ConvoyPurchaseOption list and AircraftInventoryMenu's AircraftSelectionButton rows) are
// instantiated under GameplayUICanvas after UIRenderedCanvasBehavior has converted the root
// canvas. Move them onto the VR UI layer, swap stencil Masks for RectMask2D, and hide
// ConvoyPurchaseOption.text while its cooldown overlay ("unavailable") is active so TMP
// text does not bleed through the opaque overlay in world-space VR.
internal static class AircraftSelectionMenuPatch
{
    private static readonly FieldInfo? ConvoyTextField =
        AccessTools.Field(typeof(ConvoyPurchaseOption), "text");
    private static readonly FieldInfo? ConvoyUnavailableField =
        AccessTools.Field(typeof(ConvoyPurchaseOption), "unavailable");

    [PatchPostfix(typeof(AircraftSelectionMenu), nameof(AircraftSelectionMenu.Initialize))]
    private static void Initialize(AircraftSelectionMenu __instance) => AdoptIfVr(__instance);

    [PatchPostfix(typeof(ContributeToFaction), nameof(ContributeToFaction.RefreshVehicleList))]
    private static void RefreshVehicleList(ContributeToFaction __instance)
    {
        if (!AdoptIfVr(__instance) || __instance == null) return;

        foreach (var option in __instance.GetComponentsInChildren<ConvoyPurchaseOption>(true))
            SyncConvoyTextVisibility(option);
    }

    [PatchPostfix(typeof(ConvoyPurchaseOption), "SetHoverText")]
    private static void SetConvoyHoverText(ConvoyPurchaseOption __instance) =>
        SyncConvoyTextVisibility(__instance);

    [PatchPostfix(typeof(AircraftInventoryMenu), nameof(AircraftInventoryMenu.Initialize))]
    private static void InitializeInventory(AircraftInventoryMenu __instance) => AdoptIfVr(__instance);

    private static bool IsUnderWorldSpaceCanvas(Component? component)
    {
        if (component == null) return false;
        var canvas = component.GetComponentInParent<Canvas>(true);
        return canvas != null && canvas.renderMode == RenderMode.WorldSpace;
    }

    private static bool AdoptIfVr(Component? component)
    {
        if (component == null || !IsUnderWorldSpaceCanvas(component)) return false;

        LayerHelper.SetLayerRecursive(component.transform, LayerHelper.GetVrUiLayer());
        MaskHelper.ReplaceStencilMasksWithRectMasks(component.transform);
        return true;
    }

    private static void SyncConvoyTextVisibility(ConvoyPurchaseOption? option)
    {
        if (option == null || !IsUnderWorldSpaceCanvas(option)) return;

        var text = ConvoyTextField?.GetValue(option) as TMP_Text;
        if (text == null) return;

        var unavailable = ConvoyUnavailableField?.GetValue(option) as GameObject;
        text.enabled = unavailable == null || !unavailable.activeSelf;
    }
}
