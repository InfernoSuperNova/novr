using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NOVR.VrUi.SpecialBehavior;

// Saved slot numbers are stable across aircraft, including ones without a given instrument.
internal enum Instrument { Map, Speed, Data, Altitude, Climb, Throttle, Fuel, Gear, Weapons, Flares, Power, Bearing, Horizon, MainPitch, HeadPitch, Selector,
    Nozzle, WingTilt, WingSweep, ReverseThrust, Auxiliary, RotorRpm, Autopilot, AutoTurret, TargetScreen, Count }
internal enum Attachment { Aircraft, Hybrid, Hmd, Eyes }

[Serializable]
internal sealed class InstrumentLayout
{
    public int version = 5;
    public InstrumentSettings[] items = new InstrumentSettings[(int)Instrument.Count];
    public DockMotion motion = new();

    public InstrumentLayout()
    {
        for (int i = 0; i < items.Length; i++) items[i] = Defaults((Instrument)i);
    }

    internal static InstrumentSettings Defaults(Instrument id) => id == Instrument.Selector
        ? new InstrumentSettings { custom = true, mode = Attachment.Eyes }
        : new InstrumentSettings { keepVisible = id == Instrument.Nozzle };

    // The shipped Unity player can omit nested plugin types in JsonUtility.
    // Use the game's managed serializer for both the edit snapshot and disk.
    internal string Save() => JsonConvert.SerializeObject(this);

    internal static InstrumentLayout Read(string json)
    {
        var root = JObject.Parse(json);
        int version = (int?)root["version"] ?? 0;
        if (version == 1 && root["items"] == null) return new(); // version-only Unity saves
        int expected = version switch
        {
            1 or 2 => (int)Instrument.Selector,
            3 => (int)Instrument.Nozzle,
            4 => (int)Instrument.TargetScreen,
            5 => (int)Instrument.Count,
            _ => -1
        };
        if (root["items"] is not JArray entries || entries.Count != expected) throw new JsonException("Invalid HUD layout");
        foreach (var entry in entries)
        {
            if (entry["air"] is not JObject air || entry["head"] is not JObject head)
                throw new JsonException("Missing HUD pose");
            if (version == 1)
            {
                air["size"] = head["size"] = (int?)entry["size"] ?? 100;
                foreach (var pose in new[] { air, head })
                    if ((bool?)pose["overrideRoll"] != true) pose["roll"] = 0;
                entry["eyes"] = head.DeepClone();
            }
            else if (entry["eyes"] is not JObject) throw new JsonException("Missing eye pose");
        }
        while (entries.Count < (int)Instrument.Count)
            entries.Add(JObject.FromObject(Defaults((Instrument)entries.Count)));
        root["version"] = 5;
        var layout = root.ToObject<InstrumentLayout>();
        if (layout == null || !layout.Valid()) throw new JsonException("Invalid HUD settings");
        return layout;
    }

    internal bool Valid()
    {
        if (version != 5 || items == null || items.Length != (int)Instrument.Count ||
            motion == null || !motion.Valid()) return false;
        foreach (var p in items)
            if (p == null || (uint)p.mode > (uint)Attachment.Eyes ||
                p.air == null || !p.air.Valid() || p.head == null || !p.head.Valid() ||
                p.eyes == null || !p.eyes.Valid()) return false;
        return true;
    }

    // The pitch ladders and horizon encode actual attitude.
    internal static bool CanRotate(Instrument id) => (id >= Instrument.Map && id <= Instrument.Bearing) || (id >= Instrument.Selector && id < Instrument.Count);

    internal bool WantsGaze() => Array.Exists(items, p => p.custom && p.visible && p.mode == Attachment.Eyes);

}

[Serializable]
internal sealed class InstrumentSettings
{
    public bool custom, keepVisible;
    public Attachment mode = Attachment.Hybrid;
    public bool visible = true;
    public HudEndpoint air = new(), head = new(), eyes = new();

    internal HudEndpoint Moving => mode == Attachment.Eyes ? eyes : head;

    internal float ResolveBlend(float automatic, bool? preview) =>
        preview.HasValue ? (preview.Value ? 1 : 0) : mode switch
        {
            Attachment.Aircraft => 0,
            Attachment.Hybrid => automatic,
            _ => 1
        };
}

[Serializable]
internal sealed class HudEndpoint
{
    // Tangent-plane adjustments relative to the aircraft prefab, in thousandths of radius.
    public int x, y, depth, opacity = 100;
    public int size = 100, roll;
    public int height = 100, renderScale = 100, span = 70;
    internal const int Limit = 6000;

    // The two angles are measured independently in the horizontal and vertical planes.
    internal static double Degrees(float anchor, int offset, float forward) =>
        Math.Atan2(anchor + offset, forward) * 180 / Math.PI;
    internal static int Offset(float anchor, double degrees, float forward) =>
        (int)Math.Round(Math.Max(-Limit, Math.Min(Limit, forward * Math.Tan(degrees * Math.PI / 180) - anchor)));

    internal bool Valid() => height >= 25 && height <= 250 && renderScale >= 50 && renderScale <= 200 &&
        span >= 30 && span <= 150 && size >= 25 && size <= 250 && roll >= -180 && roll <= 180 &&
        x >= -Limit && x <= Limit && y >= -Limit && y <= Limit &&
        (depth == 0 || depth >= 2 && depth <= 1000) && opacity >= 0 && opacity <= 100;
}

[Serializable]
internal sealed class DockMotion
{
    // Negative angles and zero gain inherit game / NOVR settings.
    public int leave = -1, back = -1, milliseconds = 250, gain;
    internal bool Valid() => leave >= -1 && leave <= 120 && back >= -1 && back <= 120 &&
        milliseconds >= 0 && milliseconds <= 2000 && (gain == 0 || gain >= 50 && gain <= 200);
}

internal struct DockTransition
{
    private float _progress;
    private bool _following;
    internal float Step(float angle, float leave, float back, int milliseconds, float dt)
    {
        if (angle > leave) _following = true;
        else if (angle <= Math.Min(leave, back)) _following = false;
        var delta = milliseconds == 0 ? 1 : 1000 * dt / milliseconds;
        _progress = Math.Max(0, Math.Min(1, _progress + (_following ? delta : -delta)));
        return _progress * _progress * (3 - 2 * _progress);
    }
}
