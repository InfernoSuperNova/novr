using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi;
using NuclearOption.MissionEditorScripts;
using UnityEngine;

namespace NOVR.Patches.UI;

// Keeps CustomizeMissionMenu visible above NativeVrUiRoot, ensures repeated opens edit
// the saved temp mission copy on MissionPicker, hides underlying sibling panels on
// MainCanvas so menu text cannot bleed through, and adopts layer/RectMask2D on its tabs
// and dynamically instantiated FactionSettingsTab supply rows.
internal static class CustomizeMissionMenuPatch
{
    private static readonly FieldInfo? HolderField =
        AccessTools.Field(typeof(global::CustomizeMissionMenu), "holder");
    private static readonly FieldInfo? MissionsPickerField =
        AccessTools.Field(typeof(global::CustomizeMissionMenu), "missionsPicker");
    private static readonly FieldInfo? MissionField =
        AccessTools.Field(typeof(global::CustomizeMissionMenu), "mission");
    private static readonly FieldInfo? InventoryPanelField =
        AccessTools.Field(typeof(FactionSettingsTab), "inventoryPanel");

    private static GameObject? _activeHolder;

    public static bool IsOpen => _activeHolder != null && _activeHolder.activeInHierarchy;

    [PatchPrefix(typeof(global::CustomizeMissionMenu), "OpenCustomizeMenu")]
    private static void OpenCustomizeMenuPrefix(global::CustomizeMissionMenu __instance)
    {
        // CloseCustomizeMenu replaces missionsPicker.Mission via SetMissionWithoutNotify,
        // leaving CustomizeMissionMenu.mission pointing at the pre-copy instance. Sync
        // from missionsPicker.Mission so reopening edits the latest customized copy.
        var picker = MissionsPickerField?.GetValue(__instance) as global::MissionPicker;
        if (picker != null && picker.Mission != null)
            MissionField?.SetValue(__instance, picker.Mission);
    }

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
        if (!holder.TryGetComponent<CoveredSiblings>(out _))
            holder.AddComponent<CoveredSiblings>();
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

    // Hides active sibling panels (e.g. MissionPicker / SinglePlayerMenu) under MainCanvas
    // while CustomizeMissionMenu's holder is active so underlying text cannot overlap in VR.
    private sealed class CoveredSiblings : MonoBehaviour
    {
        private readonly List<(CanvasGroup Group, float Alpha, bool BlocksRaycasts, bool Added)> _hidden = new();

        private void OnEnable()
        {
            Restore();
            var rootCanvas = GetComponentInParent<Canvas>(true)?.rootCanvas;
            var stopParent = rootCanvas != null ? rootCanvas.transform : null;

            var current = transform;
            while (current != null && current != stopParent)
            {
                var parent = current.parent;
                if (parent == null) break;

                for (var index = 0; index < parent.childCount; index++)
                {
                    var sibling = parent.GetChild(index);
                    if (sibling == current || !sibling.gameObject.activeSelf) continue;

                    var hadGroup = sibling.TryGetComponent<CanvasGroup>(out var group);
                    if (!hadGroup)
                        group = sibling.gameObject.AddComponent<CanvasGroup>();

                    _hidden.Add((group, group.alpha, group.blocksRaycasts, !hadGroup));
                    group.alpha = 0f;
                    group.blocksRaycasts = false;
                }

                current = parent;
            }
        }

        private void OnDisable() => Restore();

        private void OnDestroy() => Restore();

        private void Restore()
        {
            for (var index = 0; index < _hidden.Count; index++)
            {
                var (group, alpha, blocksRaycasts, added) = _hidden[index];
                if (group == null) continue;
                group.alpha = alpha;
                group.blocksRaycasts = blocksRaycasts;
                if (added) Destroy(group);
            }

            _hidden.Clear();
        }
    }
}
