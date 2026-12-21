"""Compare Unity intervals with unique compositor latches in the isolated XR profile."""
from bisect import bisect_left
from collections import Counter
from statistics import median
import csv
import hashlib
import math
import re
from pathlib import Path
import runpy
import sys


# Length-delimited Record messages from the pinned monado_metrics.pb.h.
# SessionFrame, Used and SystemFrame have only varint fields.
def varint(data, pos):
    value = 0
    for shift in range(0, 70, 7):
        b = data[pos]
        pos += 1
        value |= (b & 127) << shift
        if b < 128:
            return value, pos
    raise ValueError("invalid varint")


def records(data, include_system=False):
    i = 0
    while i < len(data):
        size, i = varint(data, i)
        end = i + size
        tag, i = varint(data, i)
        if end > len(data) or tag & 7 != 2:
            raise ValueError("invalid record")
        if tag >> 3 in (2, 3) or (include_system and tag >> 3 == 4):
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


def report_matched_repeats(draws, ends, frames, all_frames, repeats, hz, used, start, end):
    # A disjoint query has no absolute clock. Match differences in time
    # between consecutive graph ends to differences between fence signals.
    # Require the same unambiguous offset in every quarter of the run.
    sessions = {s for s,_ in frames}
    if len(sessions) != 1 or len(draws)<400:
        print('Insufficient single-session evidence for cadence alignment')
        return
    session, = sessions
    first = min(i for _,i in frames)
    offsets = []
    residuals = []
    for quarter in range(4):
        positions = [i for i in ends if 4*i//len(draws)==quarter]
        scores = []
        for offset in range(-4,5):
            errors = []
            for i in positions:
                key = first+offset+i
                a,b = all_frames.get((session,key-1)),all_frames.get((session,key))
                if a and b:
                    errors.append(abs(b[13]-a[13]-ends[i]))
            if len(errors)>=.95*len(positions):
                scores.append((median(errors),offset))
        scores.sort()
        if len(scores)<2 or scores[0][0]>250000 or scores[1][0]<2*scores[0][0]:
            print('Ambiguous GPU signal alignment, skipping per-repeat estimates')
            return
        offsets.append(scores[0][1])
        residuals.append(scores[0][0])
    if len(set(offsets))!=1:
        print('GPU signal alignment changed during capture, skipping per-repeat estimates')
        return
    print(f'Estimated runtime frame offset {offsets[0]:+d}, maximum quarterly median interval error '
          f'{max(residuals)/1e6:.3f} ms')
    # Gaps can contain other GPU work. Submission and completion are
    # measured on the runtime clock and can overlap rendering.
    for i in sorted(ends, key=ends.get, reverse=True)[:3]:
        if ends[i] < 50e6:
            break
        key = first+offsets[0]+i
        a,b = all_frames.get((session,key-1)),all_frames.get((session,key))
        if a and b:
            if abs(b[13]-a[13]-ends[i]) > 1e6:
                print(f'Long graph interval at sample {i}, preceding gap {(ends[i]-draws[i])/1e6:.2f} ms, '
                      f'graph {draws[i]/1e6:.2f} ms, runtime signal alignment uncertain')
                continue
            print(f'Long graph interval at sample {i}, preceding gap {(ends[i]-draws[i])/1e6:.2f} ms, '
                  f'graph {draws[i]/1e6:.2f} ms, wait returns {(b[10]-a[10])/1e6:.2f} ms apart, '
                  f'submissions {(b[12]-a[12])/1e6:.2f} ms apart, signals {(b[13]-a[13])/1e6:.2f} ms apart')
    # Link each one-second delivery window to the graphs whose first
    # compositor latch landed inside it. Exclude disjoint boundaries and
    # unlatched frames from the paired means, retaining the true latch count.
    second = 1_000_000_000
    times = sorted(t for t in used.values() if start <= t < end)
    windows = sustained_counts(times, start, end)
    if windows:
        for label, count in [('slowest', min(windows)), ('fastest', max(windows))]:
            begin = start + windows.index(count) * (second // 10)
            indices = [i for i in ends if begin <= used.get((session, first+offsets[0]+i), -1) < begin+second]
            if len(indices) < .90*count:
                print(f'Insufficient paired coverage for {label} second')
                continue
            graph = sum(draws[i] for i in indices)/len(indices)/1e6
            gap = sum(ends[i]-draws[i] for i in indices)/len(indices)/1e6
            print(f'Estimated {label} second at {(begin-start)/second:.1f}s, {count} latches, '
                  f'{len(indices)} paired, mean graph {graph:.3f} ms, preceding gap {gap:.3f} ms')
    if hz != 90:
        return
    pending = [frame-first-offsets[0] for s,frame in repeats if s==session]
    matched = [i for i in pending if 0<=i<len(draws)]
    if not matched:
        return
    budget = 1e9/hz
    direct = sum(draws[i]>budget for i in matched)
    recent = sum(max(draws[max(0,i-3):i+1])>budget for i in matched)
    print(f'Estimated match for {len(matched)}/{len(repeats)} repeats awaiting signal, '
          f'{direct} successors over budget, {recent} with overrun in successor or preceding 3 frames')
    percentiles('  Estimated successor stereo graph',[draws[i] for i in matched])
    # Compare with all complete samples. Do not infer that an inter-graph
    # gap is idle time, or that the successor alone caused a missed slot.
    paired = [i for i in matched if i in ends]
    if paired:
        for label, indices in [('awaiting signal', paired), ('all', list(ends))]:
            gaps = [ends[i]-draws[i] for i in indices]
            print(f'  {label} graph within budget but consecutive ends over '
                  f'{sum(draws[i]<=budget<ends[i] for i in indices)}/{len(indices)}')
            percentiles(f'  {label} preceding gap', gaps)


def report_cadence(root, intervals, frames, all_frames, repeats, hz, used, start, end):
    # D3D11 timestamps are relative to the beginning of each disjoint
    # query. Gaps also include the mirror and any auxiliary camera work.
    with (root/'gpu-cadence.csv').open() as f:
        rows = list(csv.DictReader(f))
    if len(rows) != len(intervals) or len(rows) < 100:
        raise ValueError("Incomplete cadence sweep")
    first = int(rows[0]['frame'])
    draws, gaps, pairs = [], [], []
    ends = {}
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
            ends[i] = b-prior
        elif a != 0:
            raise ValueError("Expected query block start")
        prior = b
    for label,values in [('Stereo graph', draws), ('Between stereo graphs', gaps),
                         ('Consecutive graph ends', pairs)]:
        print(f"{label} mean {sum(values)/len(values)/1e6:.3f} ms over {len(values)} samples")
        percentiles(label, values)
    budget = 1e9/90
    print(f"Stereo graphs over 90 Hz budget {sum(t>budget for t in draws)}/{len(draws)}, "
          f"longest {max(draws)/1e6:.3f} ms")
    print(f"Between-graph gaps over 2 ms {sum(t>2e6 for t in gaps)}/{len(gaps)}, "
          f"excluded {len(rows)-1-len(gaps)} block boundaries")
    report_matched_repeats(draws, ends, frames, all_frames, repeats, hz, used, start, end)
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


def report_repeats(slots, frames, start, end, hz):
    counts = Counter()
    pending = []
    repeats = []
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
            pending.append((stamp, frames.get(prev), nxt))
            repeats.append((session,frame+1))
        else:
            counts["unsubmitted"] += 1
    print(f"Repeated selections {sum(counts.values())}, next frame "
          f"unsubmitted {counts['unsubmitted']}, awaiting GPU signal {counts['submitted']}, "
          f"signaled {counts['signaled']}, unknown {counts['unknown']}")

    if pending:
        late = [nxt[13]-t for t,_,nxt in pending]
        print(f"  Successor signaled within 0.5/1/2 ms of selection "
              + "/".join(str(sum(dt <= limit for dt in late)) for limit in (500000,1000000,2000000))
              + f" of {len(late)}")
        percentiles("  Signal delay after selection",late)
        percentiles("  Submission lead before selection",[t-nxt[12] for t,_,nxt in pending])
        delayed = sum(nxt[13]>nxt[8] for _,_,nxt in pending)
        longer = sum(prior is not None and nxt[8]-prior[8]>1.5e9/hz for _,prior,nxt in pending)
        print(f"  Successors signaling after requested display {delayed}, multi-refresh prediction steps {longer}")

    return repeats


def report_clearance_window(slots, frames, start, intervals, skips):
    # Only profile a single sustained transition. Estimate the switch from
    # Unity intervals, so the anchor need not coincide with a compositor slot.
    flags = [bool(skips[i]) for i in sorted(skips)]
    if len(flags) != len(intervals) or not flags or flags[0] or not flags[-1]:
        return
    first = flags.index(True)
    if not all(flags[first:]):
        return
    offset = sum(map(float, intervals[:first])) / 1000
    if offset < 1 or offset + 1 > sum(map(float, intervals)) / 1000:
        return
    anchor = start + round(offset * 1e9)
    print(f'Estimated clear-air switch +{offset:.3f}s')
    for name,lo in [('before',anchor-10**9),('after',anchor)]:
        repeated = 0
        successors = {}
        for (_,prev),(t,key) in zip(slots,slots[1:]):
            if not lo <= t < lo+10**9 or prev != key:
                continue
            repeated += 1
            successor = key[0],key[1]+1
            if successor in frames:
                successors.setdefault(successor,(t,frames[successor]))
        # One late submission can span two or more refreshes.
        slow = [f'{(t-anchor)/1e6:+.0f}/{(f[12]-f[10])/1e6:.2f}'
                for t,f in successors.values() if f[12]-f[10] > 8_000_000]
        print(f'  1s {name} repeats {repeated}, distinct known successors {len(successors)}, '
              f'wait return to submit >8 ms (offset/duration ms) {", ".join(slow) or "none"}')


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


def check_ao_margins(root):
    with (root/'inland.csv').open() as stream:
        expected = [r['frame'] for r in list(csv.DictReader(stream))[::10] if r['status'] == 'nearby']
    with (root/'ao-margins.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    if not expected or expected != [r['frame'] for r in rows]:
        raise ValueError('Missing or misaligned nearby samples')
    if any(r['full'] != 'nearby' or (r['half'], r['zero']) not in
           {('nearby','nearby'), ('nearby','clear'), ('clear','clear')} for r in rows):
        raise ValueError('AO box queries disagree with live checks or nested bounds')
    print('Diagnostic only. Additional AO physics queries affect timings.')
    print('AO box probes at 75, 37.5, 0 m', Counter((r['full'],r['half'],r['zero']) for r in rows))
    if 'layer6' in rows[0]:
        layers = Counter((r['layer6'],r['other']) for r in rows)
        if not set(layers) <= {('nearby','nearby'), ('nearby','clear'), ('clear','nearby')}:
            raise ValueError('Split layer probes disagree with combined AO box')
        print('AO box at 75 m by layer 6 and remainder', layers)
    if 'corners' in rows[0]:
        corners = Counter(r['corners'] for r in rows)
        if not set(corners) <= {'nearby','clear'}:
            raise ValueError('Invalid corner padding probes')
        print(f"AO corner hits {corners['nearby']}/{len(rows)}. At most "
              f"{corners['clear']/len(rows):.1%} of sampled positive boxes could clear with tighter bounds.")


def check_nearby_delivery(root):
    # Close moving inland runs have per-frame clearance telemetry instead
    # of the frozen clear-air and nearby graphs. Only accept zero skips.
    with (root / 'inland.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    count = len((root / 'frames-ms.csv').read_text().splitlines()) - 1
    result = (root / 'result.txt').read_text()
    if (count < 100 or len(rows) != count or f'clear air 0/{2*count} (' not in result or
            'world copy requests 0,' not in result or f'merged stacks {count},' not in result):
        raise ValueError('Missing nearby stereo evidence. Repeat with GPU timers.')
    for i, row in enumerate(rows):
        if (int(row['frame']) != int(rows[0]['frame']) + i or row['skip'] != '0' or
                row['status'] not in ('nearby','crowded') or
                not 75 <= float(row['vertical']) <= float(row['radial']) < 1000):
            raise ValueError('Unexpected nearby flight state. Repeat with GPU timers.')
    print('Nearby delivery only. No skipped views or world copies. Pass order unmeasured.')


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


def matched_duration(root):
    # The fixture logs the physics clock to 0.1 ms. Compare elapsed ticks
    # so fixed-step start offsets and floating-point rounding cannot bias the gate.
    with (root/'route.csv').open() as stream:
        first,last = csv.reader(stream)
    ticks = round(float(last[1])*10000) - round(float(first[1])*10000)
    return abs(ticks-600000) <= 1500


def sustained_route(root, intervals, skips):
    with (root/'flight-poses.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    policy = (root/'xr-policy.txt').read_text().splitlines()
    if 'NOVR_GPU_CADENCE=1' in policy:
        with (root/'gpu-cadence.csv').open() as stream:
            stamps = list(csv.DictReader(stream))
            ids = [row['frame'] for row in stamps]
    elif 'NOVR_GPU_TIMERS=default' in policy and not skips:
        if not rows or 'NOVR_LOW_INLAND=default' not in policy or 'NOVR_INLAND_CLOSE=1' not in policy:
            raise ValueError('Expected close control route')
        ids = [str(int(rows[0]['frame'])+i) for i in range(len(rows))]
        stamps = []
    else:
        # Sparse pass queries have no timestamp for intervening frames.
        with (root/'inland.csv').open() as stream:
            ids = [row['frame'] for row in csv.DictReader(stream)]
        stamps = []
    if not rows or len(rows) != len(intervals) or ids != [row['frame'] for row in rows]:
        raise ValueError('Missing stereo pose samples')
    elapsed = 0
    chunks = [[] for _ in range(6)]
    for row, interval in zip(rows, intervals):
        pos = tuple(float(row[k]) for k in ('x','y','z'))
        look = tuple(float(row[k]) for k in ('dx','dy','dz'))
        dt = float(interval)
        if not all(map(math.isfinite, (*pos,*look,dt))) or dt <= 0 or abs(math.hypot(*look)-1) > .001:
            raise ValueError('Invalid cockpit pose or frame interval')
        chunks[min(5, int(elapsed/10000))].append((pos,look))
        elapsed += dt
    if elapsed < 59990 or not all(chunks):
        raise ValueError('Incomplete sustained route')
    level = 'NOVR_SIMULATED_LOOK_DOWN=0' in policy
    crossing = 'NOVR_SIMULATED_SKY_SWEEP=1' in policy
    if crossing and not level:
        raise ValueError('Sky sweep requires the forward route')
    if 'NOVR_MATCH_ROUTE=1' in policy and (level or 'NOVR_SIMULATED_LOOK_DOWN=1' in policy):
        with (root/'route.csv').open() as f:
            first,last = csv.reader(f)
        if first[0] != 'start' or last[0] != 'end' or not abs(float(first[1])-15) <= .1:
            raise ValueError(f'Invalid route checkpoints: {first}, {last}')
        if {'NOVR_CPU_LOOP=1','NOVR_CPU_THREADS=1'}.intersection(policy):
            markers = dict(item.split('=',1) for item in (root/'measurement-end.txt').read_text().split())
            measured = float(markers['fixedElapsed'])
            checkpoint = float(last[1])-float(first[1])
            # Each checkpoint rounds to 0.1 ms, measured time to 1 us.
            if int(markers['frames']) != len(rows) or not abs(measured-checkpoint) <= .000101:
                raise ValueError(f'Route covers {checkpoint:.4f}s of physics, CPU capture covers {measured:.6f}s')
        if not matched_duration(root):
            print('Warning: physics timing drifted. Retain delivery metrics, exclude from matched comparison.')
        for marker,(position,_) in [(first,chunks[0][0]),(last,chunks[-1][-1])]:
            if math.dist(tuple(map(float,marker[2:])),position) > 10:
                raise ValueError('Eye position disagrees with aircraft checkpoint')
        # Validate the selected half of the sweep independently using
        # horizontal travel. Carrier spawns can have opposite headings.
        pos,(x,y,z) = chunks[0][0]
        later = chunks[0][-1][0]
        dx,dz = later[0]-pos[0],later[2]-pos[2]
        travel = math.hypot(dx,dz)
        if travel <= 1:
            raise ValueError('No initial aircraft travel')
        left = (z*dx-x*dz)/travel
        forward = (x*dx+z*dz)/travel
        if level:
            # Require a nose crossing, followed by motion to the left.
            # Use elapsed time so frame rate cannot shift the second sample.
            t = 0
            for (_,look),dt in zip(chunks[0],intervals):
                t += float(dt)
                if t >= 500:
                    break
            if not (abs(left)<.1 and abs(y)<.15 and forward>.97 and
                    (look[2]*dx-look[0]*dz)/travel > .2):
                raise ValueError('Unexpected starting phase of level sweep')
            for chunk in chunks:
                heights = [look[1] for _,look in chunk]
                if crossing:
                    if not (-.9 < min(heights) < -.65 and .65 < max(heights) < .9):
                        raise ValueError('Missing sky-to-ground sweep')
                elif not (-.45 < min(heights) < -.05 and .05 < max(heights) < .45):
                    raise ValueError('Missing level pitch sweep')
        elif not (-.61 < y < -.53 and left >= .65 and forward >= .1):
            raise ValueError('Unexpected starting phase of downward sweep')
        phase = 'level' if level else 'downward'
        if crossing:
            phase = 'sky-to-ground'
        print(f'Route checkpoints {first[1]} to {last[1]} simulated seconds, {phase} phase verified')
    for i, chunk in enumerate(chunks):
        travel = math.dist(chunk[0][0],chunk[-1][0])
        span = max(math.dist(chunk[0][1], look) for _,look in chunk)
        if travel < 1 or span < .1:
            raise ValueError(f'No confirmed flight or view sweep during segment {i+1}')
    displacement = math.dist(chunks[0][0][0],chunks[-1][-1][0])
    if skips and stamps:
        # This describes different portions of a moving route. A cost delta
        # between groups is not an estimate of the effect of disabling AO.
        for skipped in (False, True):
            durations = [(float(s['end_us'])-float(s['start_us']))*1000
                         for s in stamps if skips[int(s['frame'])] == skipped]
            if not durations:
                continue
            mode = 'clear-air skip' if skipped else 'ambient occlusion'
            late = sum(t > 1e9/90 for t in durations)
            percentiles(f'Route with {mode}, {late}/{len(durations)} over 90 Hz budget', durations)
            bins = {}
            for pose, stamp in zip(rows, stamps):
                if skips[int(stamp['frame'])] != skipped:
                    continue
                azimuth = math.degrees(math.atan2(float(pose['dx']), float(pose['dz']))) % 360
                sector = int(azimuth // 30) * 30
                bins.setdefault(sector, []).append((float(stamp['end_us'])-float(stamp['start_us']))/1000)
            for sector, values in sorted(bins.items()):
                print(f'  View azimuth {sector:3d}–{sector+30:3d}° from +Z, '
                      f'{sum(v > 1000/90 for v in values)}/{len(values)} over budget, '
                      f'mean {sum(values)/len(values):.2f} ms')
    print(f'Sustained route displacement {displacement:.0f} m, flight and view motion in all six segments')


def verify_affinity(root, selected, seconds):
    with (root/'cpu-affinity.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    times = [float(r['seconds']) for r in rows]
    if not times or times[0] > .1 or abs(times[-1]-seconds) > 1.2 or any(
            not 0 < b-a < 1.2 for a,b in zip(times,times[1:])):
        raise ValueError('Incomplete CPU affinity sampling')
    expected = set(rows[0]['allowed_union'].split() if selected == 'all' else selected.split(','))
    if not expected or any(int(r['threads']) < 2 or int(r['outside']) != 0 or
                           set(r['allowed_union'].split()) != expected for r in rows):
        raise ValueError('Player CPU affinity differs from requested set')
    print(f'Player affinity verified in {len(rows)} samples, logical CPUs '
          f'{sorted(map(int,expected))}, minimum {min(int(r["threads"]) for r in rows)} threads')


def report_cpu_demand(root, seconds, distinct):
    with (root/'thread-times.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    if sum(r['leader'] == '1' for r in rows) != 1 or any(
            abs(int(r['elapsed_ns']) / 1e9 - seconds) > .25 for r in rows):
        raise ValueError('CPU sample does not cover the measurement duration')
    def per_frame(field, prefix=''):
        return sum(int(r[field]) for r in rows if r['thread'].startswith(prefix)) / (1e6 * distinct)
    print(f"Sampled CPU ms per distinct latch, {len(rows)} persistent threads "
          f"{per_frame('cpu_ns'):.3f}, including jobs {per_frame('cpu_ns', 'Job.Worker '):.3f}")
    if any(r['thread'] == 'UnityGfxDeviceW' for r in rows):
        print(f"Graphics worker runnable wait ms per distinct latch "
              f"{per_frame('ready_ns', 'UnityGfxDeviceW'):.3f}")


def verify_workers(root, requested):
    message = f'JobSystem: Creating JobQueue using job-worker-count value {requested}'
    if message not in (root/'Player.log').read_text(errors='replace').splitlines():
        raise ValueError('Unity did not confirm the requested worker count')
    with (root/'thread-times.csv').open() as stream:
        active = [r['thread'] for r in csv.DictReader(stream)
                  if r['thread'].startswith('Job.Worker ') and int(r['cpu_ns']) > 0]
    if not active or len(active) > int(requested):
        raise ValueError(f'Unexpected active job workers {active}')
    print(f'Unity job workers requested {requested}, active during measurement {len(active)}')


def report_wakes(root, start, end, wakes, slots):
    log = (root/'wine.log').read_text(errors='replace')
    tids = set(re.findall(r'NOVR_COMPOSITOR tid=(\d+)', log))
    if not tids:
        return
    selected = dict(slots)
    traced = set()
    regular = []
    for line in re.findall(r'NOVR_WAKE ([0-9 ]+)', log):
        frame, prev, begin, predicted, sleep, plan, actual, paced, transfer, commit, finish = map(int,line.split())
        if not start <= actual < end:
            continue
        stamps = [prev,begin,predicted,sleep,actual,paced,transfer,commit,finish]
        if stamps != sorted(stamps) or wakes.get(frame) != plan:
            raise ValueError(f'Inconsistent compositor trace at {frame}')
        if frame in selected and not transfer <= selected[frame] <= commit:
            raise ValueError(f'Selection outside layer transfer at {frame}')
        traced.add(frame)
        if frame % 120 == 0:
            regular.append((actual-plan)/1e6)
        if finish-prev > 20000000 or actual-plan > 5000000:
            print(f'Compositor frame {frame} at {(actual-start)/1e9:.3f}s, '
                  f'woke {(actual-plan)/1e6:.2f} ms after plan, entered wait {(sleep-plan)/1e6:.2f} ms relative to plan')
            names = ('loop','predict','broadcast','sleep','pacing','begin/lock','transfer','commit')
            print('  ' + ', '.join(f'{n} {(b-a)/1e6:.2f} ms' for n,a,b in zip(names,stamps,stamps[1:])))
    expected = {f for f,t in slots if f % 120 == 0 and start+50e6 < t < end-50e6}
    if not regular or expected - traced:
        raise ValueError('Missing compositor heartbeat during measurement')
    print(f'Compositor wake minus plan every 120 frames, n={len(regular)}, '
          f'median {median(regular):.3f} ms, max {max(regular):.3f} ms')
    for line in re.findall(r'NOVR_METRIC ([0-9 ]+)', log):
        tid, request, acquired, done = map(int,line.split())
        if request < end and done >= start:
            print(f'Metrics thread {tid} at {(request-start)/1e9:.3f}s, '
                  f'lock wait {(acquired-request)/1e6:.2f} ms, write {(done-acquired)/1e6:.2f} ms')
    if (root/'schedule.csv').exists():
        with (root/'schedule.csv').open() as stream:
            header = next(csv.reader(stream))
        if not any(f'compositor:{tid}_run' in header for tid in tids):
            raise ValueError('Missing compositor scheduling samples')


def report(root, prefix=""):
    if (root / "interrupted.txt").exists():
        raise ValueError("Private run interrupted by a live game")
    if (root / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Failed flight. Inspect result.txt before comparing delivery.")

    if (root / "ngfx").exists():
        raise ValueError("Nsight trace overhead. Use a profiler-free run for delivery.")
    policy = root / "xr-policy.txt"
    if (root/'ao-depth.csv').exists() or policy.exists() and 'NOVR_AO_DEPTH=1' in policy.read_text().splitlines():
        raise ValueError("Depth survey includes GPU readbacks. Exclude it from delivery comparisons.")
    if policy.exists() and any(line.startswith('NOVR_DETAIL_FILTER=') and line != 'NOVR_DETAIL_FILTER=default'
                               for line in policy.read_text().splitlines()):
        raise ValueError("Mixed texture filters. Use gpu-passes.py for diagnostic timing.")
    if policy.exists() and 'NOVR_HIDDEN_AREA=paired' in policy.read_text().splitlines():
        raise ValueError("Mixed hidden area trial. Use gpu-passes.py for diagnostic timing.")
    if policy.exists() and 'NOVR_COCKPIT_COVERAGE=paired' in policy.read_text().splitlines():
        raise ValueError("Mixed cockpit coverage. Use gpu-passes.py for diagnostic timing.")
    if policy.exists() and 'NOVR_NORMAL_TRIAL=paired' in policy.read_text().splitlines():
        raise ValueError("Mixed normal passes. Use gpu-passes.py.")
    if policy.exists() and set(policy.read_text().splitlines()).intersection(('NOVR_NEAR_MATERIAL=paired','NOVR_NEAR_MATERIAL=forward','NOVR_NEAR_MATERIAL=bump','NOVR_NEAR_MATERIAL=range')):
        raise ValueError("Incomplete near terrain imagery. Use gpu-passes.py for diagnostic timing.")
    if policy.exists() and 'NOVR_TERRAIN_PACK=paired' in policy.read_text().splitlines():
        raise ValueError("Mixed terrain formats. Use gpu-passes.py or check-color-trial.py.")
    if policy.exists() and "NOVR_TEST_HORIZONTAL_SKY=paired" in policy.read_text().splitlines():
        raise ValueError("Mixed cloud sharing modes. Use gpu-passes.py for paired timing.")
    if policy.exists() and "NOVR_TEST_SUBMISSION=1" in policy.read_text().splitlines():
        raise ValueError("Distant terrain omitted during submission probe. Exclude from FPS comparisons.")
    if policy.exists() and "NOVR_TEST_EARLY_CANVAS=1" in policy.read_text().splitlines():
        print("Diagnostic only. Early canvas updates failed same-frame HUD pose checks.")
    if policy.exists() and {"NOVR_WORLD_COSTS=combined","NOVR_WORLD_COSTS=1","NOVR_WORLD_COSTS=solar","NOVR_WORLD_COSTS=depth"}.intersection(policy.read_text().splitlines()):
        raise ValueError("World omissions invalidate FPS. Use world-costs.py instead.")
    if policy.exists() and 'NOVR_AO_MARGINS=1' in policy.read_text().splitlines():
        check_ao_margins(root)
    skips = {}
    if policy.exists() and "NOVR_WORLD_COPY=1" in policy.read_text().splitlines():
        options = policy.read_text().splitlines()
        cadence = {'NOVR_GPU_CADENCE=1','NOVR_GPU_TIMERS=1'}.issubset(options)
        coverage = 'NOVR_COCKPIT_COVERAGE=1' in options
        copy_control = {'NOVR_MATCH_ROUTE=1','NOVR_TERRAIN_PRIME=1','NOVR_COCKPIT_COVERAGE=default',
                        'NOVR_COCKPIT_OCCLUSION=default','NOVR_GPU_TIMERS=default'}.issubset(options)
        untimed = (coverage or copy_control) and {'NOVR_SUSTAINED=1','NOVR_GPU_TIMERS=default'}.issubset(options)
        if (cadence or untimed) and {'NOVR_INLAND_CLOSE=1','NOVR_LOW_INLAND=bounds',
                'NOVR_SIMULATED_MOTION=1','NOVR_CLEAR_AIR=1'}.issubset(options):
            # Cadence queries pool all passes. Validate the actual close-flight
            # telemetry in place of the per-pass CSV that this mode never writes.
            if 'NOVR_SUSTAINED=1' in options and (coverage or copy_control):
                result = (root/'result.txt').read_text()
                bypass = 'Vortex coverage bypass views' in result
                if bypass:
                    if not (coverage and 'NOVR_PERF_AIRCRAFT=SmallFighter1' in options and
                            result.startswith('NOVR simulated OpenXR SmallFighter1,') and
                            'Vortex coverage bypass views 0,' in result):
                        raise ValueError('Invalid Vortex coverage bypass')
                    coverage,copy_control = False,True
                validate = runpy.run_path(str(Path(__file__).with_name('gpu-passes.py')))['check_low_flight']
                skips = validate(root, options, copy_world=copy_control, masked=coverage)
                views, clear = len(skips)*2, sum(skips.values())*2
                required = (f'verified bounds {clear}/{clear},', f'clear air {clear}/{views} (',
                            f'world copy requests {clear if copy_control else 0},', f'merged stacks {len(skips)},',
                            'masked views 0,' if copy_control else f'cockpit coverage views {views},',
                            f'terrain depth views={views},')
                if copy_control and 'cockpit coverage views' in result:
                    raise ValueError('Unexpected cockpit coverage in copy control')
                if not skips or any(field not in result for field in required):
                    raise ValueError('Missing sustained stereo coverage or clearance evidence')
                print('Verified clearance and depth request counters. Pass order unmeasured.')
            else:
                check_nearby_delivery(root)
            samples = 'gpu-cadence.csv' if cadence else 'flight-poses.csv'
            with (root/'inland.csv').open() as flight, (root/samples).open() as stamps:
                if [r['frame'] for r in csv.DictReader(flight)] != [r['frame'] for r in csv.DictReader(stamps)]:
                    raise ValueError('Samples do not match measured flight')
        elif {'NOVR_LOW_SEA=reference','NOVR_LOW_SEA=vertical',
            'NOVR_LOW_INLAND=sphere','NOVR_LOW_INLAND=bounds'}.intersection(options) and 'NOVR_GPU_TIMERS=1' in options:
            runpy.run_path(str(Path(__file__).with_name('gpu-passes.py')))['analyze'](root)
        elif {'NOVR_INLAND_CLOSE=1','NOVR_LOW_INLAND=bounds','NOVR_SIMULATED_MOTION=1',
              'NOVR_GPU_TIMERS=default','NOVR_CLEAR_AIR=1'}.issubset(options):
            check_nearby_delivery(root)
        else:
            check_world_depth(root, options)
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
    wakes, system_slots = {}, []
    for kind, f in records((root / "monado.pb").read_bytes(), include_system=True):
        if kind == 4:
            wakes[f.get(1,0)] = f[5]
            continue
        key = f.get(1, 0), f.get(2, 0)
        if kind == 3:
            if start <= f[4] < end:
                system_slots.append((f.get(3,0),f[4]))
            selections.append((f[4], key))
            used.setdefault(key, f[4])
            latches += start <= f[4] < end
        elif not f.get(14, 0):
            all_frames[key] = f
            if start <= f.get(10, 0) < end:
                frames[key] = f
    if (root/'wine.log').exists():
        report_wakes(root, start, end, wakes, system_slots)
    for (a,t),(b,u) in zip(system_slots,system_slots[1:]):
        if u-t >= 50e6 and a in wakes and b in wakes:
            print(f'Compositor selection gap {(u-t)/1e6:.2f} ms across {b-a} system frames, '
                  f'planned wakes {(wakes[b]-wakes[a])/1e6:.2f} ms apart, '
                  f'selection minus planned wake {(u-wakes[b])/1e6:.2f} ms')
    times = sorted(t for t in used.values() if start <= t < end)
    if len(times) < 2 or abs(len(frames) - len(intervals)) > 3:
        raise ValueError(f"Insufficient coverage: {len(intervals)} Unity, {len(frames)} runtime, {len(times)} used")
    settings = dict(line.split('=',1) for line in policy.read_text().splitlines() if '=' in line) if policy.exists() else {}
    if settings.get('NOVR_PLAYER_CPUS','default') != 'default':
        verify_affinity(root, settings['NOVR_PLAYER_CPUS'], seconds)
    if settings.get('NOVR_JOB_WORKERS','default') != 'default':
        verify_workers(root, settings['NOVR_JOB_WORKERS'])
    if not prefix and settings.get('NOVR_CPU_THREADS') == '1' and settings.get('NOVR_SUSTAINED') == '1':
        report_cpu_demand(root, seconds, len(times))
    seed = settings.get('NOVR_DXVK_SEED','default')
    if seed != 'default':
        source = root.parent.parent / f'novr-hud-unity.{seed}' / 'results' / 'dxvk-cache'
        inputs = {Path(name).name: digest for digest,name in
                  (line.split(None,1) for line in (root/'dxvk-inputs.txt').read_text().splitlines())}
        expected = {f.name:hashlib.sha256(f.read_bytes()).hexdigest() for f in source.glob('*.dxvk.*')}
        log = (root/'wine.log').read_text(errors='replace')
        if (inputs != expected or {Path(name).suffix for name in inputs} != {'.bin','.lut'} or
                not any('Found cache file:' in line and any(line.strip().endswith(name) for name in inputs)
                        for line in log.splitlines())):
            raise ValueError('Missing or mismatched DXVK cache evidence')
        print(f'DXVK found cache from {seed}, input hashes verified')
    hz = {'default':120, '120':120, '90':90}[settings.get('NOVR_SIMULATED_HZ','default')]
    if settings.get('NOVR_SUSTAINED') == '1':
        sustained_route(root, intervals, skips)
        counts = [bisect_left(times, start+(i+1)*10**10)-bisect_left(times, start+i*10**10) for i in range(6)]
        print('Distinct FPS in consecutive 10s segments ' + ' / '.join(f'{n/10:.1f}' for n in counts))
        if settings.get('NOVR_MATCH_ROUTE') == '1' and settings.get('NOVR_SIMULATED_LOOK_DOWN') in ('0','1'):
            # One complete simulated head sweep every six seconds. Compare
            # like phases across turns without assuming a fixed frame rate.
            for i in range(10):
                origin = start + i*6_000_000_000
                edges = [bisect_left(times,origin+j*1_000_000_000) for j in range(7)]
                phase = [b-a for a,b in zip(edges,edges[1:])]
                print(f'Sweep +{i*6:02d}s mean {(edges[-1]-edges[0])/6:.2f} FPS, '
                      f'per second {" / ".join(map(str,phase))}')
    if settings.get('NOVR_SIMULATED_STEAM_LINK') == '1':
        expected = 2 * math.degrees(math.atan(1.2795274))
        if f"FOV {expected:.1f}," not in (root/'result.txt').read_text():
            raise ValueError("Measured Steam Link FOV was requested but not observed")
    if settings.get('NOVR_SUSTAINED') == '1':
        # Average cadence can hide an isolated simulator stall during a long flight.
        slots = sorted(t for t, _ in selections if start <= t < end)
        if len(slots) < 2:
            raise ValueError('Insufficient compositor slot timestamps')
        gap = max(b-a for a,b in zip(slots,slots[1:]))
        print(f'Longest Unity interval {max(map(float,intervals)):.2f} ms, '
              f'longest compositor slot interval {gap/1e6:.2f} ms')
        if gap > 1.5e9/hz:
            print('Warning: missing simulated refresh slots. Keep stalls in frame delivery metrics.')
    if abs(latches / seconds - hz) > 1:
        raise ValueError(f"Expected {hz} Hz simulated display, got {latches / seconds:.2f} Hz")
    print(f"{seconds:.3f}s, Unity {len(intervals)}, runtime {len(frames)}, "
          f"unique first latches {len(times)} of {latches} ({len(times)/seconds:.2f} FPS)")
    selections.sort()
    report_unlatched(frames, used, [stamp for stamp, _ in selections])
    repeats = report_repeats(selections, all_frames, start, end, hz)
    if skips and not prefix:
        report_clearance_window(selections, all_frames, start, intervals, skips)
    report_submission_spacing(frames, hz)
    if not prefix and policy.exists() and 'NOVR_GPU_CADENCE=1' in policy.read_text().splitlines():
        report_cadence(root, intervals, frames, all_frames, repeats, hz, used, start, end)
    windows = sustained_counts(times, start, end)
    if windows:
        if hz == 90:
            counts = sustained_counts([t for t, _ in selections], start, end)
            full = sum(n == total and total >= 90 for n, total in zip(windows, counts))
            summary = f"{full}/{len(windows)} windows at 90+ without repeats (90 Hz ceiling)"
        else:
            summary = f"{sum(n > 90 for n in windows)}/{len(windows)} windows above 90"
        print(f"Rolling 1s unique FPS min/max {min(windows)}/{max(windows)}, {summary}")
        if hz > 90 and settings.get('NOVR_SUSTAINED') == '1':
            fixed = windows[::10]
            print(f'Nonoverlapping seconds below/at/above 90 FPS '
                  f'{sum(n<90 for n in fixed)}/{fixed.count(90)}/{sum(n>90 for n in fixed)}')
            worst = windows.index(min(windows))
            print(f'First worst rolling second starts at +{worst/10:.1f}s, '
                  f'{sum(n<90 for n in windows)} below and {windows.count(90)} exactly at 90')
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
    return len(times)/seconds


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
