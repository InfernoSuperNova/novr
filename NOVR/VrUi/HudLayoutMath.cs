using UnityEngine;

namespace NOVR.VrUi.HarmonyPatches;

internal static class HudLayoutMath
{
    // Both vectors are in XR tracking space. Reject invalid or mismatched samples
    // (more than 10 degrees off the reported gaze ray).
    internal static float? FixationDistance(Vector3 delta, Vector3 gazeForward)
    {
        var distance = delta.magnitude;
        if (!(distance >= .1f && distance < float.PositiveInfinity &&
              Vector3.Dot(delta, gazeForward) >= .984808f * distance)) return null;
        return Mathf.Min(distance, 1000f);
    }

    // The visor already includes turn gain. Only use it when gaze tracking drops.
    internal static (Quaternion, float) EyeMount(Quaternion visor, float configuredDepth,
        Quaternion head, Quaternion? localGaze, float? fixationDepth) =>
        localGaze.HasValue ? (head * localGaze.Value, fixationDepth ?? configuredDepth)
                           : (visor, configuredDepth);

    internal static float InstrumentRadius(float aircraftDistance, float visorDistance, float visorBlend)
        => 1 / Mathf.Lerp(1 / aircraftDistance, 1 / visorDistance, visorBlend);

    internal static float BearingTextureStart(float heading)
        => new SpecialBehavior.BearingArc(1000, 70, heading).Start;

    internal static Vector3 MapForward(Quaternion sceneView, Quaternion inverseHudView, Quaternion mount) =>
        (sceneView * inverseHudView) * (mount * Vector3.forward);

    internal static Vector3 HorizontalHeading(Vector3 forward, Vector3 previous)
    {
        forward.y = 0;
        // Heading is undefined when the mount or headset points straight up or down.
        return forward.sqrMagnitude > .0025f ? forward.normalized : previous;
    }

    internal static Vector3 MapOffset(Vector3 mapPosition, float visibleRotation, float scale)
    {
        var angle = visibleRotation * Mathf.Deg2Rad;
        var cos = Mathf.Cos(angle);
        var sin = Mathf.Sin(angle);
        return new Vector3(-mapPosition.x * cos + mapPosition.z * sin,
            -mapPosition.x * sin - mapPosition.z * cos, 0) * scale;
    }
}
