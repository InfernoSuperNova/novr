using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using TMPro;
using UnityEngine;

namespace NOVR.Patches.UI;

internal static class TMP_DropdownPatch
{
    private static readonly FieldInfo DropdownField = AccessTools.Field(typeof(TMP_Dropdown), "m_Dropdown");
    private static readonly FieldInfo BlockerField = AccessTools.Field(typeof(TMP_Dropdown), "m_Blocker");

    [PatchPostfix(typeof(TMP_Dropdown), nameof(TMP_Dropdown.Show))]
    private static void Show(TMP_Dropdown __instance)
    {
        if (__instance == null || !IsInVrLayerHierarchy(__instance.transform))
            return;

        var dropdown = DropdownField?.GetValue(__instance) as GameObject;
        if (dropdown == null)
            return;

        LayerHelper.SetLayerRecursive(dropdown.transform, LayerHelper.Layers.VrUi);

        // The runtime-spawned dropdown list canvas has no worldCamera of its own, so its
        // GraphicRaycaster falls back to Camera.main and misses VR cursor screen points
        // (computed from CockpitHudCamera). Inherit worldCamera from the root canvas.
        var rootCanvas = __instance.GetComponentInParent<Canvas>()?.rootCanvas;
        var dropdownCanvas = dropdown.GetComponent<Canvas>();
        if (dropdownCanvas != null && rootCanvas != null && dropdownCanvas.worldCamera == null)
            dropdownCanvas.worldCamera = rootCanvas.worldCamera;

        // Also wire the sibling Blocker canvas if present so clicking outside dismisses the list.
        var blocker = BlockerField?.GetValue(__instance) as GameObject;
        if (blocker != null)
        {
            LayerHelper.SetLayerRecursive(blocker.transform, LayerHelper.Layers.VrUi);
            var blockerCanvas = blocker.GetComponent<Canvas>();
            if (blockerCanvas != null && rootCanvas != null && blockerCanvas.worldCamera == null)
                blockerCanvas.worldCamera = rootCanvas.worldCamera;
        }

        MaskHelper.ReplaceStencilMasksWithRectMasks(dropdown.transform);
    }

    private static bool IsInVrLayerHierarchy(Transform transform)
    {
        var vrLayer = LayerHelper.Layers.VrUi;
        while (transform != null)
        {
            if (transform.gameObject.layer == (int)vrLayer)
                return true;

            transform = transform.parent;
        }

        return false;
    }
}

