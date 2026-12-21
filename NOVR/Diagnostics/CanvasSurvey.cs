using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace NOVR.Diagnostics;

// Isolated flight only. Read the queues before uGUI drains them. A queue
// entry can be culled or a no-op and is not proof of a mesh regeneration.
internal sealed class CanvasSurvey : IDisposable
{
    private static IList<ICanvasElement> Queue(string field) =>
        (IList<ICanvasElement>)typeof(CanvasUpdateRegistry)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(CanvasUpdateRegistry.instance);

    private readonly IList<ICanvasElement> _graphics = Queue("m_GraphicRebuildQueue");
    private readonly IList<ICanvasElement> _layout = Queue("m_LayoutRebuildQueue");
    private readonly Dictionary<Transform, int> _graphicHits = new(512);
    private readonly Dictionary<Transform, int> _layoutHits = new(128);
    private long _start, _elapsed, _probe;
    private int _passes;
    private bool _active;

    internal CanvasSurvey()
    {
        Canvas.preWillRenderCanvases += Before;
        Canvas.willRenderCanvases += After;
    }

    internal void Start() => _active = true;

#if NOVR_PITCH_TRIAL
    internal static bool VertexFade, UseHelper;
    private static int _frame = -1;
    private static readonly long[] LineTicks = new long[16384];
    internal static void RecordLines(long ticks)
    {
        if (_frame >= 0) LineTicks[_frame] += ticks;
    }

    private readonly bool _lines = Environment.GetEnvironmentVariable("NOVR_TEST_PITCH_LINES") == "1";
    internal void Select(int frame)
    {
        // ABBA balances linear drift within each four-block comparison.
        bool reference = frame / 15 % 4 is 0 or 3;
        VertexFade = !_lines && reference;
        UseHelper = _lines && reference;
        if (_lines)
        {
            _frame = frame;
            LineTicks[frame] = 0;
        }
    }
#endif

    private static void Count(IList<ICanvasElement> items, Dictionary<Transform,int> hits)
    {
        for (int i=0;i<items.Count;i++)
        {
            var item = items[i];
            if (item == null || item.IsDestroyed()) continue;
            var t = item.transform;
            if (!t) continue;
            hits.TryGetValue(t, out var n);
            hits[t] = n+1;
        }
    }

    private void Before()
    {
        if (!_active) return;
        var stamp = Stopwatch.GetTimestamp();
        Count(_graphics, _graphicHits);
        Count(_layout, _layoutHits);
        _start = Stopwatch.GetTimestamp();
        _probe += _start-stamp;
    }

    private void After()
    {
        if (!_active || _start == 0) return;
        _elapsed += Stopwatch.GetTimestamp()-_start;
        _start = 0;
        _passes++;
    }

    internal void Save(string directory)
    {
        _active = false;
        using var log = File.CreateText(Path.Combine(directory, "canvas.tsv"));
#if NOVR_PITCH_TRIAL
        if (_lines)
        {
            using var durations = File.CreateText(Path.Combine(directory, "pitch-submit-ms.txt"));
            for (int i = 0; i <= _frame; ++i)
                durations.WriteLine(FormattableString.Invariant($"{LineTicks[i] * 1000.0 / Stopwatch.Frequency:F6}"));
            var pitch = UnityEngine.Object.FindObjectOfType<VrUi.SpecialBehavior.PitchLadderGraphic>();
            var vertices = pitch.VerifyLines();
            if (vertices <= 0) throw new InvalidOperationException("No pitch lines");
            File.WriteAllText(Path.Combine(directory, "pitch-lines.txt"), vertices.ToString());
        }
        File.WriteAllText(Path.Combine(directory, "pitch-trial.txt"), _lines ? "helper direct direct helper 15" : "vertex renderer renderer vertex 15");
#endif
        log.WriteLine($"passes={_passes} callbacksMs={_elapsed*1000.0/Stopwatch.Frequency:F3} probeMs={_probe*1000.0/Stopwatch.Frequency:F3}");
        foreach (var map in new[] {_graphicHits, _layoutHits})
        foreach (var row in map)
        {
            var t = row.Key;
            var path = t ? t.name : "<gone>";
            var type = t ? t.GetComponent<Graphic>()?.GetType().Name : "";
            while (t && t.parent) { t = t.parent; path = t.name+"/"+path; }
            log.WriteLine($"{row.Value}\t{(map==_graphicHits?"graphic":"layout")}\t{type}\t{path}");
        }
    }

    public void Dispose()
    {
        _active = false;
#if NOVR_PITCH_TRIAL
        VertexFade = UseHelper = false;
        _frame = -1;
#endif
        Canvas.preWillRenderCanvases -= Before;
        Canvas.willRenderCanvases -= After;
    }
}
