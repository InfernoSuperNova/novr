using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using NOVR.VrUi.SpecialBehavior;

internal static class HudLayoutChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("HUD editor " + label);
        }

        var layout = new InstrumentLayout();
        var selector = layout.items[(int)Instrument.Selector];
        Check(layout.Valid() && layout.items.Take((int)Instrument.Selector).All(i => !i.custom) &&
            layout.WantsGaze() && selector.mode == Attachment.Eyes, "eye selector default");
        selector.mode = Attachment.Hmd;
        var item = layout.items[(int)Instrument.Map];
        item.custom = true;
        item.air.x = -43;
        item.head.y = -15;
        item.head.x = 35;
        item.air.depth = 100;
        item.head.depth = 4;
        foreach (var mode in Enum.GetValues<Attachment>())
        {
            item.mode = mode;
            Check(item.ResolveBlend(.3f, false) == 0 && item.ResolveBlend(.3f, true) == 1, "preview " + mode);
            Check(item.ResolveBlend(.3f, null) == (mode == Attachment.Hybrid ? .3f :
                mode == Attachment.Aircraft ? 0f : 1f), "attachment " + mode);
            Check(layout.WantsGaze() == (mode == Attachment.Eyes), "opt-in gaze " + mode);
        }
        item.visible = false;
        Check(!layout.WantsGaze(), "no gaze for hidden instruments");
        layout.motion.gain = 140;
        layout.motion.leave = 40;
        layout.motion.back = 25;
        item.air.roll = 20;
        item.head.roll = -15;
        item.eyes.roll = 72;
        item.eyes.size = 155;
        item.eyes.x = 480;
        layout.items[(int)Instrument.HeadPitch].visible = false;
        Check(InstrumentLayout.CanRotate(Instrument.Map) && InstrumentLayout.CanRotate(Instrument.Bearing) &&
            !InstrumentLayout.CanRotate(Instrument.Horizon) && !InstrumentLayout.CanRotate(Instrument.MainPitch) &&
            !InstrumentLayout.CanRotate(Instrument.HeadPitch), "attitude references protected");
        layout.items[(int)Instrument.MainPitch].head.height = 180;
        layout.items[(int)Instrument.HeadPitch].air.renderScale = 135;
        layout.items[(int)Instrument.Bearing].head.span = 120;
        var saved = layout.Save();
        var copy = InstrumentLayout.Read(saved);
        Check(copy.items[(int)Instrument.MainPitch].head.height == 180 &&
            copy.items[(int)Instrument.HeadPitch].air.renderScale == 135 &&
            copy.items[(int)Instrument.Bearing].head.span == 120 &&
            !copy.WantsGaze(), "per-pose scales and selector opt-out");
        var restored = copy.items[0];
        Check(copy.Valid() && restored.air.depth == 100 && restored.head.depth == 4 &&
            restored.head.y == -15 && restored.head.x == 35 && restored.air.x == -43 && !restored.visible &&
            !copy.items[(int)Instrument.HeadPitch].visible && copy.motion.gain == 140 &&
            copy.motion.leave == 40 && copy.motion.back == 25, "global motion and enable switches");
        Check(restored.Moving.roll == 72 && restored.Moving.size == 155 && restored.Moving.x == 480,
            "independent eye pose");
        restored.mode = Attachment.Hybrid;
        Check(restored.Moving.roll == -15 && restored.air.roll == 20 &&
            InstrumentLayout.Read(copy.Save()).items[0].eyes.roll == 72, "preserve inactive poses");
        Check(InstrumentLayout.Read("""{"version":1}""").Valid(), "version-only Unity save");
        var legacy = JObject.Parse(saved);
        var entries = (JArray)legacy["items"];
        entries.RemoveAt((int)Instrument.TargetScreen);
        legacy["version"] = 4;
        var v4 = InstrumentLayout.Read(legacy.ToString());
        var screen = v4.items[(int)Instrument.TargetScreen];
        Check(v4.Valid() && screen.visible && !screen.custom && v4.items[0].eyes.roll == 72,
            "v4 migration adds the drone display without changing existing poses");
        screen.visible = false;
        Check(!InstrumentLayout.Read(v4.Save()).items[(int)Instrument.TargetScreen].visible,
            "target camera visibility round trip");
        while (entries.Count > (int)Instrument.Nozzle) entries.RemoveAt(entries.Count - 1);
        legacy["version"] = 3;
        var v3 = InstrumentLayout.Read(legacy.ToString());
        Check(v3.items[(int)Instrument.Selector].mode == Attachment.Hmd &&
            v3.items.Skip((int)Instrument.Nozzle).All(x => x.visible && !x.custom),
            "v3 migration preserves selector and initializes special instruments");
        var nozzle = v3.items[(int)Instrument.Nozzle];
        Check(nozzle.keepVisible && !v3.items[(int)Instrument.WingSweep].keepVisible, "angle visibility defaults");
        nozzle.keepVisible = false;
        nozzle.custom = true;
        nozzle.air.x = -235;
        Check(InstrumentLayout.Read(v3.Save()).items[(int)Instrument.Nozzle].air.x == -235 &&
            !InstrumentLayout.Read(v3.Save()).items[(int)Instrument.Nozzle].keepVisible &&
            v3.items[(int)Instrument.WingTilt].air.x == 0, "separate aircraft gauge settings");
        entries.RemoveAt((int)Instrument.Selector);
        legacy["version"] = 2;
        foreach (var entry in legacy["items"])
        foreach (var name in new[] { "head", "eyes", "air" })
        {
            var pose = (JObject)entry[name];
            pose.Remove("height"); pose.Remove("renderScale"); pose.Remove("span");
        }
        var v2 = InstrumentLayout.Read(legacy.ToString());
        Check(v2.WantsGaze() && v2.items[0].eyes.x == 480 && v2.items[0].head.height == 100 &&
            v2.items[0].head.span == 70 && v2.items[0].air.renderScale == 100, "v2 scale defaults and selector");
        legacy["version"] = 1;
        foreach (JObject entry in legacy["items"]) { entry.Remove("eyes"); entry["size"] = 85; }
        var migrated = InstrumentLayout.Read(legacy.ToString()).items[0];
        Check(migrated.air.size == 85 && migrated.eyes.size == 85 && migrated.eyes.x == 35 &&
            !ReferenceEquals(migrated.eyes, migrated.head), "independent migrated poses");
        for (int angle = -140; angle <= 140; angle++)
        foreach (int anchor in new[] { -435, 0, 190, 440 })
        {
            var offset = HudEndpoint.Offset(anchor, angle * .5, 1000);
            Check(Math.Abs(HudEndpoint.Degrees(anchor, offset, 1000) - angle * .5) < .03, "degree round trip");
        }
        restored.head.roll = 181;
        Check(!copy.Valid(), "invalid roll");
        restored.head.roll = 0;
        restored.head.depth = 1;
        Check(!copy.Valid(), "invalid near plane");

        foreach (var span in new[] { 30, 70, 150 })
        for (int heading = -360; heading <= 360; heading++)
        {
            var arc = new BearingArc(440, span, heading);
            var center = (arc.Start * 360 + span * .5 + 180) % 360;
            Check(Math.Abs(Math.IEEERemainder(center - heading, 360)) < .001, "atlas center");
            Check(arc.Split > 0 && arc.Split <= 1 && arc.Start + arc.Split * span / 360 <= 1.00001,
                "atlas seam");
            foreach (var x in new[] { -300, 0, 300 })
            {
                var pt = arc.Point(x, 0);
                Check(Math.Abs(Math.Sqrt(pt.x * pt.x + Math.Pow(pt.z + arc.Radius, 2)) - arc.Radius) < .001 &&
                    Math.Abs(Math.Atan2(pt.x, pt.z + arc.Radius) * arc.Radius - x) < .001,
                    "bearing arc radius and marker alignment");
            }
        }
        var dock = new DockTransition();
        float Step(float angle) => dock.Step(angle, 30, 15, 250, .125f);
        Check(Step(24) == 0 && Step(31) == .5f && Step(24) == 1 && Step(16) == 1, "outward hysteresis");
        Check(Step(14) == .5f && Step(24) == 0, "return hysteresis");
        Check(Step(45) == .5f && Step(0) == 0, "reverse in transit");
        Check(dock.Step(90, 30, 15, 0, 0) == 1 && dock.Step(0, 0, 0, 0, 0) == 0, "instant transition");
        foreach (var hz in new[] { 30, 60, 90, 120, 144 })
        {
            var motion = new DockTransition();
            float previous = 0;
            for (int frame = 0; frame < (hz + 3) / 4; frame++)
            {
                var next = motion.Step(45, 30, 10, 250, 1f / hz);
                Check(next >= previous && next <= 1, "smooth bounded transition");
                previous = next;
            }
            Check(Math.Abs(previous - 1) < 1e-5, "frame-rate independence");
        }
        Console.WriteLine("HUD layout, four attachment modes, three saved poses, degree positions, global motion and transitions passed.");
    }
}
