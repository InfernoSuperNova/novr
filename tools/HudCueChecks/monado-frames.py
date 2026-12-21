"""Compare Unity intervals with unique compositor latches in the isolated XR profile."""
from bisect import bisect_left
from collections import Counter
import csv
import math
from pathlib import Path
import runpy
import sys


# Length-delimited Record messages from the pinned monado_metrics.pb.h.
# Only SessionFrame and Used are needed. Their fields are all varints.
def varint(data, pos):
    value = 0
    for shift in range(0, 70, 7):
        b = data[pos]
        pos += 1
        value |= (b & 127) << shift
        if b < 128:
            return value, pos
    raise ValueError("invalid varint")


def records(data):
    i = 0
    while i < len(data):
        size, i = varint(data, i)
        end = i + size
        tag, i = varint(data, i)
        if end > len(data) or tag & 7 != 2:
            raise ValueError("invalid record")
        if tag >> 3 in (2, 3):
            length, i = varint(data, i)
            if i + length != end:
                raise ValueError("invalid message length")
            fields = {}
            while i < end:
                key, i = varint(data, i)
                if key & 7:
                    raise ValueError("unexpected field")
                fields[key >> 3], i = varint(data, i)
            yield tag >> 3, fields
        i = end


def percentiles(label, samples):
    ordered = sorted(samples)
    values = [ordered[math.ceil(len(ordered) * p / 100) - 1] / 1e6 for p in (50, 95, 99)]
    print(f"{label} ms p50/p95/p99 " + " / ".join(f"{v:.2f}" for v in values))


def sustained_counts(times, start, end):
    # Full half-open one-second windows every 100 ms. Use the actual clock,
    # including stalls where the compositor only reused an older frame.
    second = 1_000_000_000
    return [bisect_left(times, t + second) - bisect_left(times, t)
            for t in range(start, end - second + 1, second // 10)]


def report_cadence(root, intervals, frames):
    # D3D11 timestamps are relative to the beginning of each disjoint
    # query. Gaps also include the mirror and any auxiliary camera work.
    with (root/'gpu-cadence.csv').open() as f:
        rows = list(csv.DictReader(f))
    if len(rows) != len(intervals) or len(rows) < 100:
        raise ValueError("Incomplete cadence sweep")
    first = int(rows[0]['frame'])
    draws, gaps, pairs = [], [], []
    for i, row in enumerate(rows):
        a,b = (float(row[k])*1000 for k in ('start_us','end_us'))
        if (int(row['frame']) != first+i or int(row['block']) != i//64 or
                not 0 <= a < b or not math.isfinite(b)):
            raise ValueError(f"Invalid cadence stamp {row}")
        draws.append(b-a)
        if i%64:
            if a < prior:
                raise ValueError("Reversed GPU timestamps")
            gaps.append(a-prior)
            pairs.append(b-prior)
        elif a != 0:
            raise ValueError("Expected query block start")
        prior = b
    for label,values in [('Stereo graph', draws), ('Between stereo graphs', gaps),
                         ('Consecutive graph ends', pairs)]:
        print(f"{label} mean {sum(values)/len(values)/1e6:.3f} ms over {len(values)} samples")
        percentiles(label, values)
    print(f"Between-graph gaps over 2 ms {sum(t>2e6 for t in gaps)}/{len(gaps)}, "
          f"excluded {len(rows)-1-len(gaps)} block boundaries")
    # Compare populations, since the measurement windows can differ by
    # a frame. Closely spaced notifications can hide a long preceding wait.
    signals = [f[13]-frames[s, i-1][13] for (s, i), f in frames.items()
               if (s, i-1) in frames]
    if signals:
        print(f"GPU notifications under 2 ms apart {sum(t < 2e6 for t in signals)}/{len(signals)}, "
              f"minimum graph duration {min(draws)/1e6:.3f} ms")


def report_unlatched(frames, used, slots):
    # Look outside the measurement window for the next frame and the last
    # latch. A frame delivered just after the window is not a dropped frame.
    missed = [(key, f) for key, f in frames.items() if key not in used]
    print(f"Submitted frames never latched: {len(missed)} of {len(frames)}")
    if not missed:
        return
    late = sum(f[13] > f[8] for _, f in missed)
    paired = 0
    replaced = 0
    for (session, frame), f in missed:
        nxt = (session, frame + 1)
        if nxt not in used:
            continue
        paired += 1
        # The very next compositor latch after this GPU signal already
        # used its successor. The signal does not tell us lock/queue time.
        i = bisect_left(slots, f[13])
        if i < len(slots) and slots[i] == used[nxt]:
            replaced += 1
    print(f"  GPU signal after requested display: {late}/{len(missed)}")
    print(f"  Next latch after GPU signal used successor: {replaced}/{len(missed)} "
          f"({paired} successors latched)")
    percentiles("  Unlatched GPU signal to requested display", [f[8]-f[13] for _, f in missed])


def report_repeats(slots, frames, start, end):
    counts = Counter()
    for (_, prev), (stamp, key) in zip(slots, slots[1:]):
        if key != prev or not start <= stamp < end:
            continue
        session, frame = key
        nxt = frames.get((session, frame + 1))
        if not nxt:
            counts["unknown"] += 1
        elif nxt[13] <= stamp:
            counts["signaled"] += 1
        elif nxt[12] <= stamp:
            counts["submitted"] += 1
        else:
            counts["unsubmitted"] += 1
    print(f"Repeated selections {sum(counts.values())}, next frame "
          f"unsubmitted {counts['unsubmitted']}, awaiting GPU signal {counts['submitted']}, "
          f"signaled {counts['signaled']}, unknown {counts['unknown']}")


def report_submission_spacing(frames, hz):
    pairs = [(frames[session, frame-1], f) for (session, frame), f in frames.items()
             if (session, frame-1) in frames]
    if not pairs:
        return
    # GPU signals are observed by the runtime. Unity can queue graphics
    # commands before xrEndFrame, so this is not a GPU idle measurement.
    percentiles("Runtime GPU signal interval", [b[13]-a[13] for a, b in pairs])
    threshold = 1.5e9 / hz
    for label, lo, hi in (("one", 0, threshold), ("multiple", threshold, math.inf)):
        group = [(a, b) for a, b in pairs if lo < b[8]-a[8] <= hi]
        if not group:
            continue
        print(f"Predicted display step {label} refresh(es), "
              f"prior GPU signal before submission {sum(a[13]<b[12] for a,b in group)}/{len(group)}")
        percentiles("  Prediction to wait return", [b[10]-b[9] for _, b in group])
        percentiles("  Submission interval", [b[12]-a[12] for a, b in group])


def check_world_depth(root, settings):
    def world_views(mode):
        views = []
        active = False
        for line in (root / (mode+"-graph.txt")).read_text().splitlines():
            if line.startswith("Camera "):
                active = line.startswith("Camera NOVR Main Camera renderer=")
                if active:
                    views.append([])
            elif active:
                views[-1].append(line.split(" |")[0])
        if len(views) != 2:
            raise ValueError(f"Expected two world views in {mode}")
        return views

    ground = "NOVR_PERF_GROUND=1" in settings
    masked = ('NOVR_COCKPIT_COVERAGE=1' in settings or
              ('NOVR_COCKPIT_OCCLUSION=1' in settings and 'NOVR_EXPECT_NO_PANEL=1' not in settings))
    for mode in (["clear-air"] if ground else ["clear-air","nearby"]):
        for names in world_views(mode):
            if ground or mode == "nearby":
                if names.count("Blit SSAO") != 1 or names.count("DepthNormalOnlyPass") != 1 or "Copy Depth" in names:
                    raise ValueError("Expected normal depth and ambient occlusion near geometry")
            elif masked:
                if names.count("Draw Depth Only") != 1 or "Copy Depth" in names:
                    raise ValueError("Cockpit masking must retain independent world depth")
            elif (names.count("Copy Depth") != 1 or "Draw Depth Only" in names or
                  names.index("Copy Depth") != names.index("DrawObjectsPass")+1 or
                  names.index("Copy Depth") >= names.index("DrawSkyboxPass")):
                raise ValueError("Expected world depth resolve immediately after opaque geometry")


def report(root, prefix=""):
    if (root / "interrupted.txt").exists():
        raise ValueError("Private run interrupted by a live game")
    if (root / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Failed flight. Inspect result.txt before comparing delivery.")

    policy = root / "xr-policy.txt"
    if policy.exists() and 'NOVR_TERRAIN_PACK=paired' in policy.read_text().splitlines():
        raise ValueError("Mixed terrain formats. Use gpu-passes.py or check-color-trial.py.")
    if policy.exists() and "NOVR_TEST_HORIZONTAL_SKY=paired" in policy.read_text().splitlines():
        raise ValueError("Mixed cloud sharing modes. Use gpu-passes.py for paired timing.")
    if policy.exists() and "NOVR_TEST_SUBMISSION=1" in policy.read_text().splitlines():
        raise ValueError("Distant terrain omitted during submission probe. Exclude from FPS comparisons.")
    if policy.exists() and "NOVR_TEST_EARLY_CANVAS=1" in policy.read_text().splitlines():
        print("Diagnostic only. Early canvas updates failed same-frame HUD pose checks.")
    if policy.exists() and {"NOVR_WORLD_COSTS=1","NOVR_WORLD_COSTS=solar","NOVR_WORLD_COSTS=depth"}.intersection(policy.read_text().splitlines()):
        raise ValueError("World omissions invalidate FPS. Use world-costs.py instead.")
    if policy.exists() and "NOVR_WORLD_COPY=1" in policy.read_text().splitlines():
        options = policy.read_text().splitlines()
        if {'NOVR_LOW_SEA=reference','NOVR_LOW_SEA=vertical',
            'NOVR_LOW_INLAND=sphere','NOVR_LOW_INLAND=bounds'}.intersection(options) and 'NOVR_GPU_TIMERS=1' in options:
            runpy.run_path(str(Path(__file__).with_name('gpu-passes.py')))['analyze'](root)
        else:
            check_world_depth(root, policy.read_text().splitlines())
    if policy.exists() and "NOVR_SIMULATED_GPU_POLL=1" in policy.read_text().splitlines():
        if "NOVR simulated GPU polling enabled" not in (root / "wine.log").read_text(errors="replace"):
            raise ValueError("Polling requested but unconfirmed. Rebuild the simulated runtime.")
        print("Diagnostic compositor with 250 us sleeps between GPU checks")
    if policy.exists() and "NOVR_GPU_COVERAGE=1" in policy.read_text().splitlines():
        raise ValueError("Coverage probe intentionally clips world draws. Use gpu-coverage.py instead.")
    offset = int((root / "clock-offset-ns.txt").read_text())
    start = (root / (prefix+"measurement-start.txt")).stat().st_mtime_ns - offset
    intervals = (root / (prefix+"frames-ms.csv")).read_text().splitlines()[1:]
    seconds = sum(map(float, intervals)) / 1000
    end = start + round(seconds * 1e9)
    used, frames = {}, {}
    all_frames = {}
    selections = []
    latches = 0
    for kind, f in records((root / "monado.pb").read_bytes()):
        key = f.get(1, 0), f.get(2, 0)
        if kind == 3:
            selections.append((f[4], key))
            used.setdefault(key, f[4])
            latches += start <= f[4] < end
        elif not f.get(14, 0):
            all_frames[key] = f
            if start <= f.get(10, 0) < end:
                frames[key] = f
    times = sorted(t for t in used.values() if start <= t < end)
    if len(times) < 2 or abs(len(frames) - len(intervals)) > 3:
        raise ValueError(f"Insufficient coverage: {len(intervals)} Unity, {len(frames)} runtime, {len(times)} used")
    settings = dict(line.split('=',1) for line in policy.read_text().splitlines() if '=' in line) if policy.exists() else {}
    hz = {'default':120, '120':120, '90':90}[settings.get('NOVR_SIMULATED_HZ','default')]
    if settings.get('NOVR_SIMULATED_STEAM_LINK') == '1':
        expected = 2 * math.degrees(math.atan(1.2795274))
        if f"FOV {expected:.1f}," not in (root/'result.txt').read_text():
            raise ValueError("Measured Steam Link FOV was requested but not observed")
    if abs(latches / seconds - hz) > 1:
        raise ValueError(f"Expected {hz} Hz simulated display, got {latches / seconds:.2f} Hz")
    print(f"{seconds:.3f}s, Unity {len(intervals)}, runtime {len(frames)}, "
          f"unique first latches {len(times)} of {latches} ({len(times)/seconds:.2f} FPS)")
    selections.sort()
    report_unlatched(frames, used, [stamp for stamp, _ in selections])
    report_repeats(selections, all_frames, start, end)
    report_submission_spacing(frames, hz)
    if not prefix and policy.exists() and 'NOVR_GPU_CADENCE=1' in policy.read_text().splitlines():
        report_cadence(root, intervals, frames)
    windows = sustained_counts(times, start, end)
    if windows:
        if hz == 90:
            counts = sustained_counts([t for t, _ in selections], start, end)
            full = sum(n == total and total >= 90 for n, total in zip(windows, counts))
            summary = f"{full}/{len(windows)} windows at 90+ without repeats (90 Hz ceiling)"
        else:
            summary = f"{sum(n > 90 for n in windows)}/{len(windows)} windows above 90"
        print(f"Rolling 1s unique FPS min/max {min(windows)}/{max(windows)}, {summary}")
    gaps = [b-a for a, b in zip(times, times[1:])]
    percentiles("Unique latch interval", gaps)
    # At 90 Hz small variations in estimated vblank times straddle 11.11 ms.
    # Count actual skipped slots separately from the raw time distribution.
    slots = [round(dt * hz / 1e9) for dt in gaps]
    if hz == 120:
        print(f"{sum(dt > 1e9 / 90 for dt in gaps) / len(gaps):.1%} of unique intervals over 90 Hz budget")
    else:
        print(f"{sum(n > 1 for n in slots)/len(slots):.1%} of unique intervals missed a 90 Hz slot")
    if min(slots) < 1:
        raise ValueError("Multiple first latches in one simulated refresh")
    buckets = [slots.count(1), slots.count(2), sum(n >= 3 for n in slots)]
    print("Unique intervals at 1 / 2 / 3+ refreshes " + " / ".join(f"{n/len(slots):.1%}" for n in buckets))
    percentiles("Begin to first latch", [used[k]-f[11] for k, f in frames.items() if k in used])
    percentiles("Wait return to first latch", [used[k]-f[10] for k, f in frames.items() if k in used])
    for name, a, b in (("Runtime prediction to wait return", 9, 10),
                       ("Wait return to begin", 10, 11), ("Begin to submit", 11, 12),
                       ("Submit to GPU completion signal", 12, 13)):
        percentiles(name, [f[b]-f[a] for f in frames.values()])


if __name__ == "__main__":
    root = Path(sys.argv[1])
    report(root)
    if (root / "scenery0-measurement-start.txt").exists():
        lines = [s for s in (root / "scenery-costs.txt").read_text().splitlines()
                 if s.startswith(("split=", "omit="))]
        if len(lines) != 6 or not (root / "result.txt").read_text().startswith("NOVR simulated OpenXR"):
            raise ValueError("Incomplete scenery survey")
        for i, line in enumerate(lines):
            print(line)
            report(root, f"scenery{i}-")
    for comparison in root.glob('*origins-costs.txt'):
        if not (root / 'result.txt').read_text().startswith('NOVR simulated OpenXR'):
            raise ValueError('Cloud comparison did not complete')
        costs = comparison.read_text().splitlines()
        if len(costs) != 8:
            raise ValueError('Missing cloud origin windows')
        for line in costs:
            print(line)
            report(root, line.split()[0]+'-')
