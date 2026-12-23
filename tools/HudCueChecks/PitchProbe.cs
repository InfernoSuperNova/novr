using System;
using NOVR.VrUi.SpecialBehavior;
using UnityEngine;

internal sealed class PitchProbe : PitchLadderGeometry
{
    private bool _checkLatitude;
    private int _strokes;
    private int _labels;
    private int _visorStrokes;

    internal void Run()
    {
        for (int yaw = -180; yaw <= 180; yaw += 10)
        for (int pitch = -90; pitch <= 90; pitch += 10)
        for (int roll = -180; roll <= 180; roll += 15)
        {
            Vector3 eye = new(Sin(yaw) * Cos(pitch), Sin(pitch), Cos(yaw) * Cos(pitch));
            Vector3 right = new(Cos(yaw), 0, -Sin(yaw));
            Vector3 up = Vector3.Cross(eye, right);
            _labels = _strokes = _visorStrokes = 0;
            Draw(Vector3.up, eye, right * Cos(roll) - up * Sin(roll),
                up * Cos(roll) + right * Sin(roll), .6f, .72f);
            if (_labels > 24 || _strokes > 1024 || (yaw == 0 && pitch == 0 && _visorStrokes != 0))
                throw new InvalidOperationException($"Pitch geometry failed at {yaw}/{pitch}/{roll}.");
        }

        _checkLatitude = true;
        Vector3 moved = new(0, Sin(30), Cos(30));
        Vector3 levelRight = new(1, 0, 0);
        foreach (var width in new[] { .25f, 1f, 2.5f })
        foreach (var mainAlpha in new[] { 0f, 1f })
        {
            _labels = _strokes = _visorStrokes = 0;
            Draw(Vector3.up, Vector3.forward, levelRight, Vector3.up, width, .72f,
                moved, moved, width, mainAlpha);
            if (_labels == 0 || _strokes == 0 || _visorStrokes != (mainAlpha == 0 ? _strokes : 0))
                throw new InvalidOperationException("Overlapping custom pitch windows failed.");
        }
        int previous = 0;
        foreach (float h in new[] { .25f, 1f, 2.5f })
        {
            _labels = _strokes = 0;
            Draw(Vector3.up, Vector3.forward, levelRight, Vector3.up, 1, 0,
                Vector3.forward, Vector3.forward, 1, 1, h, 1, 2);
            if (_labels <= previous) throw new InvalidOperationException("Pitch height failed.");
            previous = _labels;
        }
        _checkLatitude = false;
    }

    protected override void Stroke(Vector3 a, Vector3 b, float thickness, float alpha)
    {
        _strokes++;
        if (IsVisorWindow) _visorStrokes++;
        if (!(Mathf.Abs(a.magnitude - 1) < .002f && Mathf.Abs(b.magnitude - 1) < .002f &&
              thickness > 0 && alpha >= 0 && alpha <= (IsVisorWindow ? .721f : 1f)))
            throw new InvalidOperationException("Invalid pitch stroke.");
    }

    protected override void Number(Vector3 point, int degrees, float angle, float alpha, bool small)
    {
        _labels++;
        if (_checkLatitude && Mathf.Abs(Vector3.Dot(point, Vector3.up) - Sin(degrees)) > .0001f)
            throw new InvalidOperationException("Moving the window changed the labelled latitude.");
        if (!(degrees % 5 == 0 && Mathf.Abs(degrees) <= 90 && Mathf.Abs(angle) < 180 &&
              alpha >= 0 && alpha <= 1 && Mathf.Abs(point.magnitude - 1) < .002f))
            throw new InvalidOperationException("Invalid pitch label.");
    }

    private static float Sin(float degrees) => Mathf.Sin(degrees * Mathf.Deg2Rad);
    private static float Cos(float degrees) => Mathf.Cos(degrees * Mathf.Deg2Rad);
}
