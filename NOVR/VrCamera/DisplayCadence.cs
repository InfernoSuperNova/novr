using System;

namespace NOVR.VrCamera;

// Give the headset time to recover after an unusually expensive display frame.
// Start the cooldown when that frame finishes, even if it missed every deadline.
internal sealed class DisplayCadence
{
    private float _next = float.NegativeInfinity;
    private bool _submitted;
    private int _frame = -2;

    internal bool Due(int frame, float now, float elapsed, bool active, bool video)
    {
        if (_frame == frame) return active && _submitted;
        if (!active || frame != _frame + 1)
            _next = float.NegativeInfinity;
        else if (video && _submitted && elapsed > .05f)
            _next = now + Math.Min(.8f, 2 * elapsed);
        _frame = frame;
        _submitted = active && now >= _next;
        if (_submitted)
        {
            var interval = video ? 1f / 30 : 1f / 20;
            _next += interval;
            if (_next <= now) _next = now + interval;
        }
        return _submitted;
    }
}
