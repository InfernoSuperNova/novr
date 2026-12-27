using System;
using System.Collections.Generic;
using NOVR.VrUi.HarmonyPatches;
using UnityEngine;
using UnityEngine.XR;

namespace NOVR.VrUi.SpecialBehavior;

internal static class HudLayouts
{
    internal static InstrumentLayout Active = new();
    internal static Instrument? Preview;
    internal static bool? ForceHead;
    internal static bool Editing;
    internal static Quaternion PreviewBasis;
    internal static Vector3 PreviewRay;
    internal static int PreviewFrame = -1;
    internal static bool GazeAvailable;
    internal static float MapAlpha = 1;
    internal static readonly bool[] Hybrid = new bool[(int)Instrument.Count];
    internal static readonly Vector3?[] Anchors = new Vector3?[(int)Instrument.Count];
    internal static readonly float[] Blend = new float[(int)Instrument.Count];

    internal static float TurnGain => Active.motion.gain == 0
        ? ModConfiguration.Instance.TargetDesignatorOvershoot.Value : Active.motion.gain * .01f;

    internal static bool ShowHeadPitch => Editing ? Active.items[(int)Instrument.HeadPitch].visible :
        ModConfiguration.Instance.ShowHmdPitchLadder.Value;

    internal static void Load(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            Active = InstrumentLayout.Read(json);
            return;
        }
        catch (Exception e) { Debug.LogWarning("[NOVR] Layout read failed " + e.Message); }
        Debug.LogWarning("[NOVR] Invalid HUD layout. Using original positions.");
    }

    internal static bool HeadOnly(Instrument id) => id is Instrument.Map or Instrument.Horizon or Instrument.HeadPitch or Instrument.Selector;
    internal static float AirDepth(Instrument id) => Hybrid[(int)id] || HeadOnly(id) ? 100 : 1000;

    private static bool TryRotation(Eyes? data, out Quaternion rotation)
    {
        if (HudGazeProfile.TryRotation(out rotation)) return true;
        if (data is not Eyes eyes ||
            !eyes.TryGetLeftEyeRotation(out var left) || !eyes.TryGetRightEyeRotation(out var right) ||
            !(Quaternion.Dot(left, left) > .9f && Quaternion.Dot(right, right) > .9f)) return false;
        rotation = Quaternion.Slerp(left, right, .5f);
        return true;
    }

    private static int _eyeFrame = -1;
    private static Quaternion _gaze;
    private static float? _fixationDepth;

    private static float? FixationDepth(InputDevice device, Eyes? data, Quaternion gaze)
    {
        if (data is not Eyes eyes || !eyes.TryGetFixationPoint(out var point)) return null;
        Vector3 origin;
        if (eyes.TryGetLeftEyePosition(out var left) && eyes.TryGetRightEyePosition(out var right))
            origin = (left + right) * .5f;
        else if (!device.TryGetFeatureValue(CommonUsages.centerEyePosition, out origin))
            return null;
        return HudLayoutMath.FixationDistance(point - origin, gaze * Vector3.forward);
    }

    internal static void ApplyGaze(ref Quaternion visor, ref float depth)
    {
        if (_eyeFrame != Time.frameCount)
        {
            _eyeFrame = Time.frameCount;
            GazeAvailable = false;
            _fixationDepth = null;
            var device = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if (device.isValid && device.TryGetFeatureValue(CommonUsages.deviceRotation, out var head) &&
                Quaternion.Dot(head, head) is > .9f and < 1.1f)
            {
                // OpenXR can supply direction while Unity Eyes supplies a fixation point.
                Eyes? data = device.TryGetFeatureValue(CommonUsages.eyesData, out var eyes) ? eyes : null;
                if (TryRotation(data, out var gaze) && Quaternion.Dot(gaze, gaze) is > .9f and < 1.1f)
                {
                    var direction = (Quaternion.Inverse(head) * gaze) * Vector3.forward;
                    if (direction.z > .3f)
                    {
                        _gaze = Quaternion.FromToRotation(Vector3.forward, direction);
                        _fixationDepth = FixationDepth(device, data, gaze);
                        GazeAvailable = true;
                    }
                }
            }
        }
        var camera = APIBus.CockpitHudCamera;
        if (camera == null) return;
        (visor, depth) = HudLayoutMath.EyeMount(visor, depth, camera.transform.rotation,
            GazeAvailable ? _gaze : null, _fixationDepth);
    }
}

internal struct InstrumentPose
{
    internal Quaternion basis;
    internal float roll;
    internal bool upright;

    internal Quaternion Facing(Vector3 ray)
    {
        if (!upright) return Quaternion.FromToRotation(Vector3.forward, ray.normalized);
        var facing = Quaternion.LookRotation(ray, Vector3.up);
        return roll == 0 ? facing : facing * Quaternion.AngleAxis(roll, Vector3.forward);
    }

    internal Vector3 offset;
    internal float radius, scale, alpha, blend, height, renderScale, span;
}

// One set of transitions per cockpit. Before-render pose refreshes never advance the clock.
internal sealed class InstrumentPlacement
{
    private const int Count = (int)Instrument.Count;
    private DockTransition _motion;
    internal float Blend { get; private set; }
    private readonly Dictionary<Transform, (CanvasGroup group, float original, bool owned)> _alpha = new();

    internal void Reset()
    {
        Array.Clear(HudLayouts.Anchors, 0, Count);
        Array.Clear(HudLayouts.Hybrid, 0, Count);
        _motion = default;
        Blend = 0;
        foreach (var (group, original, owned) in _alpha.Values)
        {
            if (group == null) continue;
            group.alpha = original;
            if (owned) UnityEngine.Object.Destroy(group);
        }
        _alpha.Clear();
    }

    internal void Advance(float angle)
    {
        var m = HudLayouts.Active.motion;
        float leave = m.leave < 0 ? PlayerSettings.hmdDockAngle : m.leave;
        float back = m.back < 0 ? PlayerSettings.HmdUndockAngle(leave) : m.back;
        Blend = _motion.Step(angle, leave, back, m.milliseconds,
            HudLayouts.Editing ? Time.unscaledDeltaTime : Time.deltaTime);
    }

    internal InstrumentPose Get(Instrument id, bool hybrid, Vector3 offset, Quaternion visor)
    {
        int i = (int)id;
        HudLayouts.Hybrid[i] = hybrid;
        HudLayouts.Anchors[i] = offset;
        var layout = HudLayouts.Active;
        var p = layout.items[i];
        bool headOnly = HudLayouts.HeadOnly(id);
        float blend = headOnly ? 1 : hybrid ? Blend : 0;
        float air = HudLayouts.AirDepth(id), head = NOVRFlightHudBehavior.Radius;
        float scale = 1, alpha = 1, roll = 0, height = 1, renderScale = 1, span = 70;
        bool? preview = HudLayouts.Preview == id ? HudLayouts.ForceHead : null;
        if (p.custom)
        {
            var moving = p.Moving;
            blend = p.ResolveBlend(Blend, preview);
            if (p.air.depth > 0) air = p.air.depth;
            if (moving.depth > 0) head = moving.depth;
            if (p.mode == Attachment.Eyes) HudLayouts.ApplyGaze(ref visor, ref head);
            offset.x += Mathf.Lerp(p.air.x, moving.x, blend);
            offset.y += Mathf.Lerp(p.air.y, moving.y, blend);
            scale = Mathf.Lerp(p.air.size, moving.size, blend) * .01f;
            alpha = Mathf.Lerp(p.air.opacity, moving.opacity, blend) * .01f;
            height = Mathf.Lerp(p.air.height, moving.height, blend) * .01f;
            renderScale = Mathf.Lerp(p.air.renderScale, moving.renderScale, blend) * .01f;
            span = Mathf.Lerp(p.air.span, moving.span, blend);
            roll = Mathf.LerpAngle(p.air.roll, moving.roll, blend);
        }
        else if (preview.HasValue) blend = preview.Value ? 1 : 0;
        HudLayouts.Blend[i] = blend;
        var basis = Quaternion.Slerp(Quaternion.identity, visor, blend);
        if (HudLayouts.Preview == id)
        {
            HudLayouts.PreviewBasis = basis;
            HudLayouts.PreviewRay = basis * (Vector3.forward * 1000 + offset).normalized;
            HudLayouts.PreviewFrame = Time.frameCount;
        }
        return new InstrumentPose {
            basis = basis,
            upright = InstrumentLayout.CanRotate(id),
            roll = roll, height = height, renderScale = renderScale, span = span,
            radius = HudLayoutMath.InstrumentRadius(air, head, blend),
            offset = offset, alpha = (id == Instrument.HeadPitch ? HudLayouts.ShowHeadPitch : p.visible) ? alpha : 0, scale = scale, blend = blend
        };
    }

    internal void Opacity(Transform item, float value)
    {
        // Boot owns these groups until their saved alpha has been restored.
        if (Patches.HUD.BootHandlerPatch.AnimatingOpacity(item))
        {
            if (value == 0 && item.TryGetComponent<CanvasGroup>(out var fading)) fading.alpha = 0;
            return;
        }
        if (!_alpha.TryGetValue(item, out var state) || state.group == null)
        {
            if (value >= 1) return;
            var group = item.GetComponent<CanvasGroup>();
            bool owned = group == null;
            if (owned) group = item.gameObject.AddComponent<CanvasGroup>();
            if (group == null) return;
            _alpha[item] = state = (group, group.alpha, owned);
        }
        var alpha = state.original * value;
        if (state.group.alpha != alpha) state.group.alpha = alpha;
    }
}
