using UnityEngine;

namespace NOVR.VrUi.HarmonyPatches;

internal static class HudLayoutMath
{
    internal static float InstrumentRadius(float aircraftDistance, float visorDistance, float visorBlend)
        => 1 / Mathf.Lerp(1 / aircraftDistance, 1 / visorDistance, visorBlend);

    internal static float BearingTextureStart(float heading)
        => new SpecialBehavior.BearingArc(1000, 70, heading).Start;

    internal static Vector3 MapOffset(Vector3 mapPosition, float visibleRotation, float scale)
    {
        var angle = visibleRotation * Mathf.Deg2Rad;
        var cos = Mathf.Cos(angle);
        var sin = Mathf.Sin(angle);
        return new Vector3(-mapPosition.x * cos + mapPosition.z * sin,
            -mapPosition.x * sin - mapPosition.z * cos, 0) * scale;
    }
}
