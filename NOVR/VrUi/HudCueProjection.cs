using UnityEngine;

namespace NOVR.VrUi.HarmonyPatches;

internal static class HudCueProjection
{
    internal const float Radius = 1000f;

    internal static float ContactRadius(float rangeMetres, bool linear) =>
        Mathf.Clamp(linear ? rangeMetres * .01f : 16f * Mathf.Sqrt(rangeMetres / 1000f), 6f, 128f);

    internal static bool TryProject(Vector3 viewPoint, Vector3 hudOrigin, Quaternion hudRotation, out Vector3 position)
    {
        position = Vector3.zero;
        if (!(viewPoint.z > 0) || !IsFinite(viewPoint.x) || !IsFinite(viewPoint.y) || !IsFinite(viewPoint.z))
            return false;

        // Scale before normalizing. The points may be very near the eye or far
        // enough that squaring their unscaled coordinates would overflow.
        var largest = Mathf.Max(Mathf.Abs(viewPoint.x), Mathf.Max(Mathf.Abs(viewPoint.y), viewPoint.z));
        var direction = (viewPoint / largest).normalized;
        position = hudOrigin + hudRotation * direction * Radius;
        return true;
    }

    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
