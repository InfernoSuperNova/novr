using UnityEngine;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(300)]
public class NOVRHMDBehavior : UIRenderedCanvasBehavior
{
    private NOVRFlightHudBehavior _hud = null!;
    private Transform? _map;
    internal Quaternion MapBasis { get; private set; }
    internal int MapFrame { get; private set; } = -1;
    private Transform? _bearing, _horizon, _speed, _altitude;
    private CanvasGroup? _speedGroup, _altitudeGroup;

    public override void Awake()
    {
        base.Awake();
        _hud = GetComponentInParent<NOVRFlightHudBehavior>();
        _map = transform.Find("LowerLeftPanel");
        _bearing = transform.Find("Bearing");
        _horizon = transform.Find("ArtificialHorizon") ?? transform.Find("Artificial Horizon");
        _speed = transform.Find("Speed");
        _altitude = transform.Find("Altitude");
        if (_speed != null) _speedGroup = _speed.gameObject.AddComponent<CanvasGroup>();
        if (_altitude != null) _altitudeGroup = _altitude.gameObject.AddComponent<CanvasGroup>();
    }

    // The legacy HMD normally shows a second readout when the pilot looks away.
    // Keep it as a fallback only for instruments without a moving physical counterpart.
    internal void SetDockedReadouts(bool speed, bool altitude)
    {
        if (_speedGroup != null) _speedGroup.alpha = speed ? 0 : 1;
        if (_altitudeGroup != null) _altitudeGroup.alpha = altitude ? 0 : 1;
    }

    private void LateUpdate()
    {
        var origin = APIBus.CockpitHudCamera.transform.position;
        var rotation = _hud.Orientation;
        var radius = NOVRFlightHudBehavior.Radius;
        VisorPose.Place(transform, origin, rotation, Vector3.zero, radius, Vector3.one);
        Align(_horizon, 0, 202, .5f);
        if (_map != null)
        {
            var anchor = _map.Find("HUDMapAnchor");
            var pivot = anchor == null ? Vector3.zero : anchor.localPosition * .6f;
            Align(_map, -435, -245, .6f, pivot);
        }
    }

    internal void ApplyLayout(InstrumentPlacement placement)
    {
        Apply(_horizon, Instrument.Horizon, new Vector3(0, 202), .5f);
        Apply(_map, Instrument.Map, new Vector3(-435, -245), .6f);

        void Apply(Transform? item, Instrument id, Vector3 offset, float size)
        {
            if (item == null) return;
            var pose = placement.Get(id, false, offset, transform.rotation);
            // The detached map samples ancestor groups once. Apply its edit alpha on
            // the independent canvas instead of adding another group after attachment.
            if (id == Instrument.Map)
            {
                HudLayouts.MapAlpha = pose.alpha;
                // Inherit the mount before panel offsets, inward curvature and cosmetic roll.
                MapBasis = pose.basis;
                MapFrame = Time.frameCount;
            }
            else placement.Opacity(item, pose.alpha);
            if (id != Instrument.Map && !HudLayouts.Active.items[(int)id].custom &&
                !(HudLayouts.Preview == id && HudLayouts.ForceHead.HasValue)) return;
            // Express the desired ray in the near visor's frame, compensating for its scale.
            var ray = Quaternion.Inverse(transform.rotation) * pose.basis * (Vector3.forward * 1000 + pose.offset);
            var factor = pose.radius / NOVRFlightHudBehavior.Radius * 1000 / ray.magnitude;
            var facing = Quaternion.Inverse(transform.rotation) * pose.basis *
                pose.Facing(Vector3.forward * 1000 + pose.offset);
            var anchor = id == Instrument.Map ? item.Find("HUDMapAnchor") : null;
            item.localScale = Vector3.one * (size * pose.scale * factor);
            item.localRotation = facing;
            item.localPosition = ray * factor - Vector3.forward * 1000 -
                facing * (anchor == null ? Vector3.zero : Vector3.Scale(anchor.localPosition, item.localScale));
        }
    }

    internal void SetReadoutDepth(float radius)
    {
        // The legacy readouts live under the near visor. Compensate for its
        // scale so any readout shown alongside docked instruments shares their depth.
        var depthRatio = radius / NOVRFlightHudBehavior.Radius;
        Align(_bearing, 0, 258, depthRatio: depthRatio);
        Align(_speed, -180, 20, depthRatio: depthRatio);
        Align(_altitude, 190, 0, depthRatio: depthRatio);
    }

    private static void Align(Transform? item, float x, float y, float scale = 1, Vector3 pivot = default,
        float depthRatio = 1)
    {
        if (item == null) return;
        var ray = new Vector3(x, y, 1000);
        var factor = 1000 * depthRatio / ray.magnitude;
        var facing = Quaternion.FromToRotation(Vector3.forward, ray.normalized);
        item.localScale = Vector3.one * (scale * factor);
        item.localRotation = facing;
        item.localPosition = ray * factor - Vector3.forward * 1000 - facing * (pivot * factor);
    }
}
