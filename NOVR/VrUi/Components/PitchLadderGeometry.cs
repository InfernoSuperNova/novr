using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

// Unit sphere in cockpit coordinates. Both windows sample the same latitude circles.
// Width changes azimuth coverage only, never the vertical scale or pitch values.
internal abstract class PitchLadderGeometry
{
    private Vector3 _up, _eye, _eyeRight, _eyeUp;
    private Vector3 _noseHeading = Vector3.forward, _headHeading = Vector3.forward;
    private float _trackedRoll, _roll;
    protected bool IsVisorWindow { get; private set; }

    protected abstract void Stroke(Vector3 a, Vector3 b, float thickness, float alpha);
    protected abstract void Number(Vector3 point, int degrees, float angle, float alpha, bool small);

    internal void Draw(Vector3 up, Vector3 eye, Vector3 right, Vector3 eyeUp, float width, float opacity,
        Vector3? primary = null, Vector3? secondary = null, float mainWidth = 1, float mainAlpha = 1,
        float primaryHeight = 1, float secondaryHeight = 1, float primaryRender = 1, float secondaryRender = 1)
    {
        _up = up;
        _eye = eye;
        _eyeRight = right;
        _eyeUp = eyeUp;
        _roll = Mathf.Abs(Mathf.Atan2(Vector3.Dot(right, up), Vector3.Dot(eyeUp, up)) * Mathf.Rad2Deg);
        _trackedRoll = Mathf.Clamp(_trackedRoll, Mathf.Max(0, _roll - 5), _roll + 5);

        var fixedAxis = primary ?? Vector3.forward;
        var movingAxis = secondary ?? eye;
        if (mainAlpha > .01f) Window(fixedAxis, ref _noseHeading, mainWidth, mainAlpha, false, primaryHeight, primaryRender);
        var separation = Vector3.Angle(fixedAxis, movingAxis);
        var fade = mainAlpha <= .01f ? 1 : Smooth((separation - 8) / (7 + 8 * width));
        if (opacity * fade > .01f)
            Window(movingAxis, ref _headHeading, width, opacity * fade, true, secondaryHeight, secondaryRender);
    }

    private static float Smooth(float x)
    {
        x = Mathf.Clamp01(x);
        return x * x * (3 - 2 * x);
    }

    private void Window(Vector3 axis, ref Vector3 heading, float width, float opacity, bool small, float height, float renderScale)
    {
        IsVisorWindow = small;
        var horizontal = Vector3.ProjectOnPlane(axis, _up);
        // Hold a stable meridian at the pole where heading itself is undefined.
        if (horizontal.sqrMagnitude < 1e-6f) horizontal = Vector3.ProjectOnPlane(heading, _up);
        if (horizontal.sqrMagnitude < 1e-6f) horizontal = Vector3.Cross(_eyeRight, _up);
        if (horizontal.sqrMagnitude < 1e-6f) horizontal = Vector3.Cross(_eyeUp, _up);
        heading = horizontal.normalized;
        var east = Vector3.Cross(_up, heading);
        var elevation = Mathf.Asin(Mathf.Clamp(Vector3.Dot(axis, _up), -1, 1)) * Mathf.Rad2Deg;
        var polar = Smooth((Mathf.Abs(elevation) - 71) / 12);
        for (var b = -85; b <= 85; b += 5)
        {
            var delta = Mathf.Abs(b - elevation) / height;
            var alpha = opacity * (1 - Smooth(small ? (delta - 8) / 6 : (delta - 12) / 8));
            if (alpha < .01f) continue;
            var major = b % 10 == 0;
            var radius = Mathf.Cos(b * Mathf.Deg2Rad);
            var center = _up * Mathf.Sin(b * Mathf.Deg2Rad);
            var cap = polar * Smooth((Mathf.Abs(b) - 60) / 15);
            var span = Mathf.Min(85, width * (b == 0 ? 12 : major ? 10 : 7) / radius);
            var gap = Mathf.Min(span * .6f, (small ? 1.65f : 3) / radius);
            var start = gap * (1 - cap);
            var end = Mathf.Lerp(span, 180, cap);
            var thickness = (b == 0 ? 3.4f : major ? 2.5f : 1.8f) * renderScale;
            var count = Mathf.Max(2, Mathf.CeilToInt((end - start) * radius / (b < 0 ? .8f : .55f)));
            for (var side = -1; side <= 1; side += 2)
            {
                var first = center + Meridian(heading, east, side * start) * radius;
                for (var i = 1; i <= count; i++)
                {
                    var angle = side * Mathf.Lerp(start, end, (float)i / count);
                    var next = center + Meridian(heading, east, angle) * radius;
                    if (b >= 0 || (i & 1) == 1) Stroke(first, next, thickness, alpha);
                    first = next;
                }
                if (b != 0 && cap < .9f)
                {
                    var hook = (b - Mathf.Sign(b) * 1.3f * (1 - cap)) * Mathf.Deg2Rad;
                    Stroke(first, _up * Mathf.Sin(hook) + Meridian(heading, east, side * end) * Mathf.Cos(hook),
                        thickness, alpha);
                }
                if (major && cap < .85f)
                {
                    var point = center + Meridian(heading, east, side * (span + 2.9f * renderScale / radius)) * radius;
                    Label(point, b, alpha * (1 - cap), small);
                }
            }
            if (major && cap > .15f)
            {
                var latitude = (b - Mathf.Sign(b) * 1.8f) * Mathf.Deg2Rad;
                Label(_up * Mathf.Sin(latitude) + east * Mathf.Cos(latitude), b, alpha * cap, small);
            }
        }
        float poleDistance = (90 - Mathf.Abs(elevation)) / height;
        if (poleDistance < 20)
            Pole(elevation > 0, opacity * Smooth((20 - poleDistance) / 10), small, renderScale);
    }

    private static Vector3 Meridian(Vector3 heading, Vector3 east, float angle)
    {
        var radians = angle * Mathf.Deg2Rad;
        return heading * Mathf.Cos(radians) + east * Mathf.Sin(radians);
    }

    private void Label(Vector3 point, int b, float alpha, bool small)
    {
        if (Vector3.Dot(point, _eye) < .1f) return;
        var tangent = Vector3.Cross(_up, point);
        var angle = Mathf.Atan2(Vector3.Dot(tangent, _eyeUp), Vector3.Dot(tangent, _eyeRight)) * Mathf.Rad2Deg;
        var blend = Smooth((Mathf.Abs(angle) + _trackedRoll - _roll - 60) / 60);
        Number(point, b, angle - Mathf.Sign(angle) * 180 * blend, alpha, small);
    }

    private void Pole(bool top, float alpha, bool small, float renderScale)
    {
        var point = top ? _up : -_up;
        if (Vector3.Dot(point, _eye) < .1f) return;
        var x = Vector3.Cross(_eyeUp, point).normalized * (.017f * renderScale);
        var y = Vector3.Cross(point, x);
        if (top)
        {
            var last = point + x;
            for (var i = 1; i <= 32; i++)
            {
                var next = point + Meridian(x, y, i * 11.25f);
                Stroke(last, next, 2 * renderScale, alpha);
                last = next;
            }
            Stroke(point - x * .5f, point + x * .5f, 2 * renderScale, alpha);
            Stroke(point - y * .5f, point + y * .5f, 2 * renderScale, alpha);
        }
        else
        {
            for (var i = 0; i < 4; i++)
            {
                var a = point + Meridian(x, y, i * 90);
                var b = point + Meridian(x, y, (i + 1) * 90);
                Stroke(a, Vector3.Lerp(a, b, .36f), 2 * renderScale, alpha);
                Stroke(Vector3.Lerp(a, b, .64f), b, 2 * renderScale, alpha);
            }
        }
        Number((point - y * 2.24f).normalized, top ? 90 : -90, 0, alpha, small);
    }
}
