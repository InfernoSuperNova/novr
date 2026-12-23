using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

// Coordinates are local to the tangent plane through the middle of the tape.
// Both the atlas and its independent marker images use the same circular arc.
internal readonly struct BearingArc
{
    internal const float Width = 600;
    internal readonly float Radius, Span, Start;
    internal BearingArc(float radius, float span, float center)
    {
        Radius = radius;
        Span = span;
        Start = Mathf.Repeat((center + 180 - span * .5f) / 360, 1);
    }

    internal float Units => Width / Span;
    internal float Split => Mathf.Min(1, (1 - Start) * 360 / Span);
    internal Vector3 Point(float x, float y) => new(
        Radius * Mathf.Sin(x / Radius), y, Radius * (Mathf.Cos(x / Radius) - 1));
}
