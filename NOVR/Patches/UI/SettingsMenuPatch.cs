using System.Collections.Generic;
using NOVR.PatchHelper;
using UnityEngine;

namespace NOVR.Patches.UI;

// The game instantiates its settings menu, and each tab's contents, after NOVR has converted
// the canvas they land on. Move them onto the VR UI layer, swap stencil masks for RectMask2D,
// and hide lower siblings so the pause menu does not show through the settings panel in VR.
internal static class SettingsMenuPatch
{
    [PatchPostfix(typeof(SettingsMenu), nameof(SettingsMenu.Start))]
    private static void Start(SettingsMenu __instance)
    {
        if (!Adopt(__instance)) return;
        if (!__instance.TryGetComponent<CoveredSiblings>(out _))
            __instance.gameObject.AddComponent<CoveredSiblings>();
    }

    [PatchPostfix(typeof(SettingsMenu), nameof(SettingsMenu.OpenMenu))]
    private static void OpenMenu(SettingsMenu __instance) => Adopt(__instance);

    [PatchPostfix(typeof(SettingsMenu), nameof(SettingsMenu.CloseSettingsMenu))]
    private static void CloseSettingsMenu()
    {
        CloseControlMapperIfOpen();
    }

    private static void CloseControlMapperIfOpen()
    {
        if (GameManager.controlMapper != null && GameManager.controlMapper.isOpen)
            GameManager.controlMapper.Close(true);
    }

    private static bool Adopt(SettingsMenu menu)
    {
        if (menu == null || !IsUnderVrCanvas(menu.transform.parent))
            return false;

        LayerHelper.SetLayerRecursive(menu.transform, LayerHelper.GetVrUiLayer());
        MaskHelper.ReplaceStencilMasksWithRectMasks(menu.transform);
        return true;
    }

    private static bool IsUnderVrCanvas(Transform? transform)
    {
        var vrLayer = (int)LayerHelper.GetVrUiLayer();
        while (transform != null)
        {
            if (transform.gameObject.layer == vrLayer)
                return true;

            transform = transform.parent;
        }

        return false;
    }

    private sealed class CoveredSiblings : MonoBehaviour
    {
        private readonly List<(CanvasGroup Group, float Alpha, bool BlocksRaycasts)> _hidden = new();
        private int _adoptedHierarchyCount = -1;

        private void Start()
        {
            var rootCanvas = GetComponentInParent<Canvas>(true)?.rootCanvas;
            var stopParent = rootCanvas != null ? rootCanvas.transform : null;

            var current = transform;
            while (current != null && current != stopParent)
            {
                var parent = current.parent;
                if (parent == null) break;

                for (var index = 0; index < current.GetSiblingIndex(); index++)
                {
                    var sibling = parent.GetChild(index).gameObject;
                    if (!sibling.activeSelf) continue;

                    if (!sibling.TryGetComponent<CanvasGroup>(out var group))
                        group = sibling.AddComponent<CanvasGroup>();

                    _hidden.Add((group, group.alpha, group.blocksRaycasts));
                    group.alpha = 0f;
                    group.blocksRaycasts = false;
                }

                current = parent;
            }
        }

        private void LateUpdate()
        {
            var count = transform.hierarchyCount;
            if (count == _adoptedHierarchyCount) return;
            _adoptedHierarchyCount = count;
            Adopt(GetComponent<SettingsMenu>());
        }

        private void OnDisable()
        {
            CloseControlMapperIfOpen();
        }

        private void OnDestroy()
        {
            CloseControlMapperIfOpen();
            foreach (var (group, alpha, blocksRaycasts) in _hidden)
            {
                if (group == null) continue;
                group.alpha = alpha;
                group.blocksRaycasts = blocksRaycasts;
            }
        }
    }
}
