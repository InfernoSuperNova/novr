using UnityEngine;
using UnityEngine.UI;

namespace NOVR;

public static class MaskHelper
{
    /// <summary>
    /// Replaces every enabled stencil-based <see cref="Mask"/> under <paramref name="root"/> with a
    /// <see cref="RectMask2D"/>, and reports how many were converted.
    /// </summary>
    /// <remarks>
    /// Masked graphics render through a stencil material that only draws where the mask wrote
    /// stencil value 1. That write does not survive NOVR's world-space HUD render path, so anything
    /// under a Mask disappears once its canvas moves to world space — blank rows in the targeting
    /// menu's TargetListSelector, empty dropdown lists, and so on. RectMask2D clips via the
    /// _ClipRect shader uniform instead, which needs no stencil buffer.
    /// </remarks>
    public static int ReplaceStencilMasksWithRectMasks(Transform? root)
    {
        if (root == null) return 0;

        var converted = 0;
        var masks = root.GetComponentsInChildren<Mask>(true);
        foreach (var mask in masks)
        {
            if (!mask.enabled) continue;

            var maskObject = mask.gameObject;
            var showMaskGraphic = mask.showMaskGraphic;
            var maskGraphic = mask.GetComponent<Graphic>();

            // Disabling rather than destroying drops the stencil material (Mask.OnDisable restores
            // its graphic's material and notifies children to recalculate) and stays inspectable.
            mask.enabled = false;

            // An enabled Mask suppresses its own graphic when showMaskGraphic is false; with the
            // Mask off, that graphic would start drawing its UIMask sprite as a solid block.
            if (!showMaskGraphic && maskGraphic != null)
                maskGraphic.enabled = false;

            if (!maskObject.TryGetComponent<RectMask2D>(out _))
                maskObject.AddComponent<RectMask2D>();

            converted++;
        }

        return converted;
    }
}
