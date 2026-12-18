using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi;
using NuclearOption.MissionEditorScripts;
using UnityEngine;

namespace NOVR.Patches.UI;

// Keeps CustomizeMissionMenu visible above NativeVrUiRoot and adopts layer/RectMask2D on
// its tabs and dynamically instantiated FactionSettingsTab supply rows.
internal static class CustomizeMissionMenuPatch
{
    private static readonly FieldInfo? HolderField =
        AccessTools.Field(typeof(global::CustomizeMissionMenu), "holder");
    private static readonly FieldInfo? InventoryPanelField =
        AccessTools.Field(typeof(FactionSettingsTab), "inventoryPanel");

    private static GameObject? _activeHolder;

    public static bool IsOpen => _activeHolder != null && _activeHolder.activeInHierarchy;

    [PatchPostfix(typeof(global::CustomizeMissionMenu), "OpenCustomizeMenu")]
    private static void OpenCustomizeMenuPostfix(global::CustomizeMissionMenu __instance)
    {
        if (HolderField?.GetValue(__instance) is not GameObject holder || holder == null)
            return;

        _activeHolder = holder;
        if (APIBus.CockpitHudCamera == null)
            return;

        LayerHelper.SetLayerRecursive(holder.transform, LayerHelper.GetVrUiLayer());
        MaskHelper.ReplaceStencilMasksWithRectMasks(holder.transform);
    }

    [PatchPostfix(typeof(global::CustomizeMissionMenu), "CloseCustomizeMenu")]
    private static void CloseCustomizeMenuPostfix(global::CustomizeMissionMenu __instance)
    {
        if (HolderField?.GetValue(__instance) is GameObject holder && holder == _activeHolder)
            _activeHolder = null;
    }

    [PatchPostfix(typeof(FactionSettingsTab), "GenerateUnitList")]
    private static void GenerateUnitListPostfix(FactionSettingsTab __instance)
    {
        if (__instance == null || APIBus.CockpitHudCamera == null)
            return;

        var target = InventoryPanelField?.GetValue(__instance) as Transform ?? __instance.transform;
        if (target == null)
            return;

        LayerHelper.SetLayerRecursive(target, LayerHelper.GetVrUiLayer());
        MaskHelper.ReplaceStencilMasksWithRectMasks(target);
    }
}
