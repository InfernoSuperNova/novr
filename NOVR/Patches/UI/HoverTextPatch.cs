using HarmonyLib;
using NuclearOption.MissionEditorScripts.Buttons;
using UnityEngine;

namespace NOVR.Patches.UI;

// HoverText.Move positions tooltips by assigning raw 2D screen pixel coordinates (pos + offset)
// directly to hover.transform.position and flipping against Screen.width. On NOVR's world-space
// VR canvases (~0.003 scale at 3 m), raw pixels fling the tooltip ~1000 m off-screen. Convert the
// cursor position into root-canvas local space and clamp inside the canvas bounds instead.
internal static class HoverTextPatch
{
    [HarmonyPatch(typeof(HoverText), nameof(HoverText.Show))]
    private static class ShowPatch
    {
        [HarmonyPostfix]
        private static void Postfix(HoverText __instance, object key, GameObject? ___hover)
        {
            if (__instance == null || ___hover == null) return;

            var canvas = __instance.GetComponentInParent<Canvas>();
            if (canvas == null || canvas.renderMode != RenderMode.WorldSpace) return;

            var vrLayer = LayerHelper.GetVrUiLayer();
            if (___hover.layer != (int)vrLayer)
                LayerHelper.SetLayerRecursive(___hover.transform, vrLayer);

            if (___hover.TryGetComponent<Canvas>(out var hoverCanvas) && hoverCanvas.worldCamera == null)
                hoverCanvas.worldCamera = canvas.worldCamera ?? APIBus.CockpitHudCamera;

            // SelectionHoverText precedes ContributePanel in SelectionMenu(Clone)'s sibling order,
            // so bring it to the front to draw over sibling panels in world-space UI.
            BringToFront(__instance.transform);
            if (___hover.transform != __instance.transform)
                BringToFront(___hover.transform);

            // ShowHoverText has no OnDisable, and Unity's ExecuteEvents skips inactive Behaviours.
            // Dismiss the tooltip automatically if its owning button/panel is deactivated or destroyed.
            if (!___hover.TryGetComponent<ActiveOwnerGuard>(out var guard))
                guard = ___hover.AddComponent<ActiveOwnerGuard>();
            guard.Track(__instance, key);
        }
    }

    private static void BringToFront(Transform transform)
    {
        var parent = transform.parent;
        if (parent != null && transform.GetSiblingIndex() < parent.childCount - 1)
            transform.SetAsLastSibling();
    }

    private sealed class ActiveOwnerGuard : MonoBehaviour
    {
        private HoverText? _hoverText;
        private object? _ownerKey;

        public void Track(HoverText hoverText, object? ownerKey)
        {
            _hoverText = hoverText;
            _ownerKey = ownerKey;
        }

        private void LateUpdate()
        {
            if (_hoverText == null) return;
            if (_ownerKey is Component owner
                && (owner == null || !owner.gameObject.activeInHierarchy || (owner is Behaviour behaviour && !behaviour.enabled)))
            {
                _ownerKey = null;
                _hoverText.ForceHide();
            }
        }
    }

    [HarmonyPatch(typeof(HoverText), nameof(HoverText.Move))]
    private static class MovePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(
            HoverText __instance,
            object key,
            Vector2 pos,
            GameObject? ___hover,
            float ___offset,
            RectTransform? ___rectTransform,
            object? ___key)
        {
            if (__instance == null) return true;

            var canvas = __instance.GetComponentInParent<Canvas>();
            if (canvas == null || canvas.renderMode != RenderMode.WorldSpace) return true;

            if (___hover == null || !___hover.activeSelf || ___key != key)
                return false;

            var rootCanvas = canvas.rootCanvas;
            var rootRect = rootCanvas != null ? rootCanvas.transform as RectTransform : null;
            var cam = canvas.worldCamera ?? rootCanvas?.worldCamera ?? APIBus.CockpitHudCamera;
            if (rootRect == null || cam == null) return false;

            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rootRect, pos, cam, out var cursorInRoot))
                return false;

            var hoverRect = ___hover.transform as RectTransform;
            var width = hoverRect != null && hoverRect.rect.width > 0f
                ? hoverRect.rect.width
                : (___rectTransform != null ? ___rectTransform.rect.width : 0f);
            var height = hoverRect != null && hoverRect.rect.height > 0f
                ? hoverRect.rect.height
                : (___rectTransform != null ? ___rectTransform.rect.height : 0f);

            var bounds = rootRect.rect;
            var flipLeft = cursorInRoot.x + ___offset + width > bounds.xMax;
            var flipUp = cursorInRoot.y - ___offset - height < bounds.yMin;

            var pivot = new Vector2(flipLeft ? 1f : 0f, flipUp ? 0f : 1f);
            var offsetVec = new Vector2(flipLeft ? -___offset : ___offset, flipUp ? ___offset : -___offset);

            var minX = bounds.xMin + pivot.x * width;
            var maxX = bounds.xMax - (1f - pivot.x) * width;
            var minY = bounds.yMin + pivot.y * height;
            var maxY = bounds.yMax - (1f - pivot.y) * height;

            var targetX = minX <= maxX
                ? Mathf.Clamp(cursorInRoot.x + offsetVec.x, minX, maxX)
                : bounds.center.x;
            var targetY = minY <= maxY
                ? Mathf.Clamp(cursorInRoot.y + offsetVec.y, minY, maxY)
                : bounds.center.y;

            if (hoverRect != null) hoverRect.pivot = pivot;
            if (___rectTransform != null && ___rectTransform != hoverRect) ___rectTransform.pivot = pivot;

            ___hover.transform.position = rootRect.TransformPoint(new Vector3(targetX, targetY, 0f));
            return false;
        }
    }
}
