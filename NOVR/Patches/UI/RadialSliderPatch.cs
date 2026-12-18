using System.Reflection;
using HarmonyLib;
using NOVR.PatchHelper;
using NOVR.VrUi;
using TMPro;
using UnityEngine;

namespace NOVR.Patches.UI;

// Vanilla RadialSlider.Update computes (Input.mousePosition - transform.position),
// mixing desktop pixel coordinates with world-space transform coordinates in VR, and
// SetValue resets valueLabel world eulerAngles to zero regardless of canvas rotation.
internal static class RadialSliderPatch
{
    private static readonly FieldInfo? GrabField =
        AccessTools.Field(typeof(global::RadialSlider), "grab");
    private static readonly FieldInfo? ValueLabelField =
        AccessTools.Field(typeof(global::RadialSlider), "valueLabel");

    [PatchPrefix(typeof(global::RadialSlider), "Update")]
    private static bool UpdatePrefix(global::RadialSlider __instance)
    {
        var canvas = __instance.GetComponentInParent<Canvas>();
        if (canvas == null || canvas.renderMode != RenderMode.WorldSpace)
            return true;

        if (GrabField?.GetValue(__instance) is not true)
            return false;

        var cursor = VrUiCursor.I;
        if (cursor == null)
            return true;

        var camera = canvas.worldCamera != null ? canvas.worldCamera : APIBus.CockpitHudCamera;
        if (camera == null || __instance.transform is not RectTransform rectTransform)
            return false;

        var screenPoint = cursor.GetScreenPoint();
        if (screenPoint == Vector2.zero)
            return false;

        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(rectTransform, screenPoint, camera, out var localPoint) &&
            localPoint.sqrMagnitude > Mathf.Epsilon)
        {
            var angle = Vector3.SignedAngle(Vector3.up, new Vector3(localPoint.x, localPoint.y, 0f).normalized, -Vector3.forward);
            __instance.SetValue(angle);
        }

        return false;
    }

    [PatchPostfix(typeof(global::RadialSlider), nameof(global::RadialSlider.SetValue))]
    private static void SetValuePostfix(global::RadialSlider __instance)
    {
        var canvas = __instance.GetComponentInParent<Canvas>();
        if (canvas == null || canvas.renderMode != RenderMode.WorldSpace)
            return;

        if (ValueLabelField?.GetValue(__instance) is TextMeshProUGUI valueLabel && valueLabel != null)
            valueLabel.transform.rotation = __instance.transform.rotation;
    }
}
