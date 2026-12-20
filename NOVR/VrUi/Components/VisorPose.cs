using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

// Apply the existing angular gain once. Small errors settle gently, deliberate
// turns catch up within a frame. No velocity extrapolation or trailing spring.
internal sealed class VisorPose
{
    private Quaternion _rotation = Quaternion.identity;
    private int _frame = -2;

    internal Quaternion Sample(Quaternion head, float gain, int frame, float dt)
    {
        if (_frame == frame) return _rotation;
        var desired = Quaternion.SlerpUnclamped(Quaternion.identity, head, gain);
        var error = Quaternion.Angle(_rotation, desired);
        var weight = Response(error, dt);
        _rotation = frame != _frame + 1 || dt <= 0 || dt > .1f
            ? desired : Quaternion.Slerp(_rotation, desired, weight);
        _frame = frame;
        return _rotation;
    }

    internal static float Response(float error, float dt)
    {
        var catchUp = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.08f, .85f, error));
        return 1 - (1 - catchUp) * Mathf.Exp(-dt * 22);
    }

    internal static void Place(Transform item, Vector3 origin, Quaternion rotation,
        Vector3 offset, float distance, Vector3 scale, Vector3 pivot = default)
    {
        var ray = Vector3.forward * 1000 + offset;
        var facing = rotation * Quaternion.FromToRotation(Vector3.forward, ray.normalized);
        var factor = distance / ray.magnitude;
        item.localScale = scale * factor;
        item.SetPositionAndRotation(origin + rotation * (ray * factor) - facing * (pivot * factor), facing);
    }
}
