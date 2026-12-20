using NOVR.VrUi.HarmonyPatches;
using NOVR.Patches.HUD;
using System.Collections.Generic;
using NuclearOption.PhysicalHUD;
using UnityEngine;
using TMPro;

namespace NOVR.VrUi.SpecialBehavior;

[DefaultExecutionOrder(400)]
public class NoVrHudBehavior : UIRenderedCanvasBehavior
{
    private const float Distance = 1000f;
    private const float AircraftAttachedInstrumentDistance = 100f;
    private readonly List<(Transform Item, Vector3 Offset, bool Dock, Vector3 Scale, Vector3 Pivot)> _items = new();
    private readonly List<(TMP_Text Text, Vector3 Offset, bool Label)> _readouts = new();
    private Vector3 _column;
    private bool _columnDocks;
    private FlightHud _flight = null!;
    private Transform _visor = null!;
    private NOVRHMDBehavior _visorHud = null!;
    private Transform? _panel, _waterline;
    private Aircraft? _aircraft;
    private HUDAppManager? _extras;
    private Transform? _core;
    private bool _docked;
    private float _progress;
    internal float DockBlend => Mathf.SmoothStep(0, 1, _progress);
    internal Quaternion DockRotation => Quaternion.Slerp(Quaternion.identity, _visor.rotation, DockBlend);
    // Blend zero is aircraft-attached. Blend one follows the visor.
    // Interpolate inverse depth so stereo disparity changes smoothly.
    internal float DockRadius => HudLayoutMath.InstrumentRadius(AircraftAttachedInstrumentDistance, NOVRFlightHudBehavior.Radius, DockBlend);

    internal void Initialize(Transform hud, Transform visor, Transform? panel)
    {
        _flight = hud.GetComponentInParent<FlightHud>();
        _visor = visor;
        _visorHud = visor.GetComponent<NOVRHMDBehavior>();
        _panel = panel;
        Place(hud, "compass", 0, 310);
        _waterline = hud.Find("waterline");
        Bind(null, null);
    }

    private static void Place(Transform root, string name, float x, float y)
    {
        var item = root.Find(name);
        if (item != null) item.localPosition = new Vector3(x, y, 0);
    }

    private void Bind(Aircraft? aircraft, HUDAppManager? extras)
    {
        _items.Clear();
        _readouts.Clear();
        _aircraft = aircraft;
        _extras = extras;
        _docked = false;
        _progress = 0;
        var parameters = aircraft != null ? aircraft.GetAircraftParameters() : null;
        var prefab = parameters != null ? parameters.physicalHUDExtras : null;
        if (prefab == null && parameters != null && !string.IsNullOrEmpty(parameters.aircraftName))
        {
            var key = parameters.aircraftName + "_PhysicalHUDExtras";
            prefab = Resources.Load<GameObject>(key) ?? Resources.Load<GameObject>("PhysicalHUDExtras/" + key);
        }

        // Read the prefab without instantiating the mono rendering or its event listeners.
        var layout = prefab != null ? prefab.transform : null;
        bool speed = false, altitude = false;
        if (extras != null) LayerHelper.SetLayerRecursive(extras.transform, LayerHelper.GetVrUiLayer());
        if (extras != null && layout != null)
        {
            var root = extras.transform;
            PhysicalHudAssets.ApplyAircraft(root, layout, _panel);
            Debug.Log($"[NOVR] Bound stereo instruments to {layout.name} for {root.name}");
            Add(root.Find("GearIndicator/gearIcon"), "PhysicalGearIndicator");
            Add(root.Find("fuelGauge"), "PhysicalFuelGauge", "fuelArc");
            Add(root.Find("throttleGauge_AB"), "PhysicalThrottleGauge_AB", "throttleArc");
            Add(root.Find("throttleGauge"), "PhysicalThrottleGauge", "throttleArc");
            speed = Add(root.Find("speedGauge"), "PhysicalSpeedGauge", "Airspeed");
            altitude = Add(root.Find("Altitude"), "PhysicalAltitudeGauge");
            Add(root.Find("Climbrate"), "PhysicalClimbrateGauge");
            AddReadout("AoAGauge/AOA", "PhysicalAoADisplay");
            AddReadout("machIndicator/MachDisplay", "PhysicalMachIndicator");
            AddReadout("Gindicator/gForce", "PhysicalGIndicator", "Gindicator/gMax");

            void AddReadout(string path, string source, string? peak = null)
            {
                var physical = layout.Find(source);
                var value = root.Find(path)?.GetComponent<TMP_Text>();
                if (physical == null || value == null) return;
                if (_readouts.Count == 0)
                {
                    _column = physical.localPosition * 10;
                    _columnDocks = physical.TryGetComponent<PhysicalHUDApp>(out var app) && app.DockToVisorWhenOffBoresight;
                }
                // Use the same tangent plane for all rows. Keep the live TMP
                // objects under their controllers, including the nested labels.
                var row = Vector3.down * ((_column.y - physical.localPosition.y * 10) * 1.25f);
                _readouts.Add((value, row, false));
                var label = value.transform.Find("Label")?.GetComponent<TMP_Text>();
                if (label != null) _readouts.Add((label, row + Vector3.left * 58, true));
                if (peak != null && root.Find(peak)?.GetComponent<TMP_Text>() is { } max)
                    _readouts.Add((max, row + Vector3.down * 25, false));
            }
            Add(root.Find("BearingObject"), "PhysicalBearing");
            Add(root.Find("GameTimeObject"), "PhysicalGameTime");
            Add(root.Find("OtherTimeObject"), "PhysicalOtherTime");
            Add(root.Find("AoAIndexer"), "PhysicalAoAIndexer");
        }

        _visorHud.SetDockedReadouts(speed, altitude);

        bool Add(Transform item, string name, string? reference = null)
        {
            var physical = layout != null ? layout.Find(name) : null;
            if (item == null || physical == null) return false;
            var anchor = reference == null ? item : item.Find(reference);
            if (anchor == null) return false;
            // FlightHud writes a screen-space roll to HUDCenter during Update. Use
            // the child's local offset so that roll cannot leak into the saved layout.
            var delta = anchor == item ? Vector3.zero : Vector3.Scale(anchor.localPosition, item.localScale);
            var dock = physical.TryGetComponent<PhysicalHUDApp>(out var app) && app.DockToVisorWhenOffBoresight;
            _items.Add((item, physical.localPosition * 10f, dock, item.localScale, delta));
            return dock;
        }

        if (_panel == null) return;
        Panel("weaponPanel", "PhysicalWeaponIndicator", new Vector3(190, -170), 120);
        Panel("countermeasuresBackground", "PhysicalCounterMeasureIndicator", new Vector3(-240, -170), 70);
        Panel("PowerPanel", "", new Vector3(-98, -230), 196);

        void Panel(string child, string name, Vector3 fallback, float width)
        {
            var item = _panel.Find(child);
            if (item == null) return;
            var physical = layout != null && name.Length > 0 ? layout.Find(name) : null;
            var pos = physical != null ? physical.localPosition * 10f : fallback;
            item.localScale = Vector3.one * .5f;
            // Legacy panels pivot at top right. Physical labels start at the lower edge.
            _items.Add((item, pos, physical == null ||
                !physical.TryGetComponent<PhysicalHUDApp>(out var app) || app.DockToVisorWhenOffBoresight,
                item.localScale, new Vector3(-width, -45)));
        }
    }

    private void LateUpdate()
    {
        if (_flight == null || _visor == null) return;
        if (_core == null && PhysicalHudAssets.Core is { } core)
        {
            _core = core;
            PhysicalHudAssets.ApplyCore(_flight.transform, core);
        }
        var aircraft = _flight.CurrentAircraft;
        var extras = SceneSingleton<HUDAppManager>.i;
        if (extras != null && !extras.transform.IsChildOf(transform)) extras = null;
        if (!ReferenceEquals(aircraft, _aircraft) || !ReferenceEquals(extras, _extras))
            Bind(aircraft, extras);

        var angle = Vector3.Angle(Vector3.forward, _visor.forward);
        var limit = PlayerSettings.hmdDockAngle;
        if (angle > limit) _docked = true;
        else if (angle < PlayerSettings.HmdUndockAngle(limit)) _docked = false;
        _progress = Mathf.MoveTowards(_progress, _docked ? 1 : 0, 4f * Time.deltaTime);
        ApplyPose();
    }

    public override void OnEnable()
    {
        base.OnEnable();
        Application.onBeforeRender += ApplyPose;
    }

    public override void OnDisable()
    {
        Application.onBeforeRender -= ApplyPose;
        base.OnDisable();
    }

    private void ApplyPose()
    {
        if (_visor == null) return;
        var eye = APIBus.CockpitHudCamera.transform;
        var origin = eye.position;
        transform.SetPositionAndRotation(origin + Vector3.forward * Distance, Quaternion.identity);
        if (_waterline != null)
            _waterline.SetPositionAndRotation(origin + Vector3.forward * Distance, Quaternion.identity);
        var rotation = DockRotation;
        var radius = DockRadius;
        _visorHud.SetReadoutDepth(radius);
        if (_readouts.Count > 0)
        {
            var first = _readouts[0].Text;
            var deployment = first != null ? BootHandlerPatch.InstrumentDeployment(first.transform) : 1f;
            var ray = Vector3.forward * Distance + _column * deployment;
            var basis = _columnDocks ? rotation : Quaternion.identity;
            var facing = basis * Quaternion.FromToRotation(Vector3.forward, ray.normalized);
            var factor = (_columnDocks ? radius : Distance) / ray.magnitude;
            var start = origin + basis * (ray * factor);
            foreach (var (text, offset, label) in _readouts)
            {
                if (text == null) continue;
                var rect = text.rectTransform;
                rect.pivot = new Vector2(1, .5f);
                text.alignment = TextAlignmentOptions.MidlineRight;
                // A label already inherits its value's scale.
                var size = Mathf.Lerp(.55f, 1f, deployment);
                rect.localScale = label ? Vector3.one : Vector3.one * (.5f * factor * size);
                rect.SetPositionAndRotation(start + facing * (offset * (factor * size)), facing);
            }
        }
        foreach (var (item, offset, dock, scale, pivot) in _items)
        {
            if (item == null) continue;
            var deployment = BootHandlerPatch.InstrumentDeployment(item);
            var size = Mathf.Lerp(.55f, 1f, deployment);
            VisorPose.Place(item, origin, dock ? rotation : Quaternion.identity, offset * deployment,
                dock ? radius : Distance, scale * size, pivot * size);
        }
    }
}
