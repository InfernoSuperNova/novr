"""Attribute elapsed time on the Unity main loop, including nested callbacks."""
import csv
from bisect import bisect_left, bisect_right
import re
import runpy
from collections import Counter
from pathlib import Path
from statistics import mean, median, quantiles, correlation
import sys


def read(root):
    stack = ['PlayerSendFrameComplete']  # EndOfFrame coroutine straddles this stage
    policy = (root/'xr-policy.txt').read_text().splitlines()
    wait_stage = 'XRUpdate' if 'NOVR_TEST_INPUT_WAIT=1' in policy else 'PlayerSendFrameStarted'
    early = 'NOVR_TEST_EARLY_CANVAS=1' in policy
    prebuild = 'NOVR_TEST_EARLY_CANVAS=prebuild' in policy
    last = 0
    totals = Counter()
    frames = []
    with (root/'loop.csv').open() as f:
        for row in csv.DictReader(f):
            stamp, label, edge = int(row['elapsed_ns']), row['stage'], int(row['edge'])
            if stamp < last:
                raise ValueError('Clock moved backwards')
            totals[stack[-1] if stack else 'Unmarked'] += (stamp-last)/1e6
            last = stamp
            if edge == 0:
                if stamp:
                    totals['total'] = sum(totals.values())-totals['ticks']-totals['xr_end']
                    totals['end'] = stamp/1e6
                    frames.append(totals)
                totals = Counter()
            elif edge > 0:
                if label == 'PlayerSendFrameStarted' and (totals['PlayerUpdateCanvases'] > 0) != early:
                    raise ValueError('Unexpected canvas placement relative to render start')
                if label == 'PlayerSendFrameStarted' and (totals['CanvasPrebuild'] > 0) != prebuild:
                    raise ValueError('Unexpected canvas prebuild before render start')
                stack.append(label)
                if label == 'PhysicsFixedUpdate':
                    totals['ticks'] += 1
            elif label == wait_stage and stack and stack[-1] == label:
                totals['xr_end'] = stamp/1e6
                stack.pop()
            elif not stack or stack.pop() != label:
                raise ValueError(f'Unpaired stage {label}')
    summary = (root/'measurement-end.txt').read_text()
    data = dict(re.findall(r'(\w+)=([\w.]+)',summary))
    steps = sum(s['ticks'] for s in frames)
    expected = float(data['fixedElapsed'])/float(data['firstStep'])
    if (len(frames) != int(data['frames']) or abs(steps-expected) > .1 or
            data['firstStep'] != data['lastStep'] or not all(s['FinishFrameRendering'] for s in frames)):
        raise ValueError(f'Mismatched loop markers, {len(frames)} frames, {steps} ticks vs {summary}')
    return frames


def report(frames):
    print(f'{len(frames)} frames, {sum(s["ticks"] for s in frames)} fixed ticks')
    for ticks in sorted(set(s['ticks'] for s in frames)):
        group = [s for s in frames if s['ticks']==ticks]
        print(f'{ticks} ticks n={len(group)} interval={mean(s["total"] for s in group):.3f} ms '
              f'physics={mean(s["PhysicsFixedUpdate"] for s in group):.3f} ms')
    slow = [s for s in frames if s['total']>1000/90]
    fast = [s for s in frames if s['total']<=1000/90]
    print(f'{"Exclusive wall ms":40}    mean     p95   short    long   delta')
    for key in sorted(set().union(*frames)-{'ticks','end','xr_end'}, key=lambda k:-sum(s[k] for s in frames)):
        values = [s[key] for s in frames]
        if mean(values)<.02:
            continue
        a,b = (mean(s[key] for s in group) if group else float('nan') for group in (fast,slow))
        print(f'{key:40} {mean(values):7.3f} {quantiles(values,n=100,method="inclusive")[94]:7.3f} '
              f'{a:7.3f} {b:7.3f} {b-a:+7.3f}')



def schedule(root, frames):
    path = root/'schedule.csv'
    if not path.exists():
        return None
    with path.open() as stream:
        rows = list(csv.DictReader(stream))
    if len(rows) < 2 or not {'main','UnityGfxDeviceW','dxvk-cs'} <= {
            key[:-4].split(':')[0] for key in rows[0] if key.endswith('_run')}:
        raise ValueError('Missing scheduling counters')
    tasks = [k[:-4] for k in rows[0] if k.endswith('_run')]
    if 'dxvk-cs' in tasks:
        print('Legacy capture without unique DXVK worker IDs, skipping ambiguous workers')
        tasks = [k for k in tasks if not k.startswith('dxvk-')]
    wall = [int(row['elapsed_ns'])/1e6 for row in rows]
    mono = [int(row['monotonic_ns'])/1e6 for row in rows]
    drift = max(abs((t-wall[0])-(m-mono[0])) for t,m in zip(wall,mono))
    if drift > 2 or wall[0] > 100 or abs(wall[-1]-frames[-1]['end']) > 100:
        raise ValueError('Scheduling observer and player timestamps disagree')
    gaps = [b-a for a,b in zip(wall,wall[1:])]
    if min(gaps) <= 0:
        raise ValueError('Reversed host clock')
    long = [i for i,f in enumerate(frames) if f['total'] >= 50]
    print(f'Unity intervals >=50 ms {len(long)}, longest observer gap {max(gaps):.2f} ms')
    for i in long:
        frame = frames[i]
        labels = sorted(set(frame)-{'ticks','end','total','xr_end'}, key=lambda k:-frame[k])
        print(f"Sample {i} at {frame['end']/1000:.3f}s, {frame['total']:.2f} ms, " +
              ', '.join(f'{k} {frame[k]:.2f}' for k in labels[:3]))
        # Exclude the edges because the file marker only estimates the origin.
        lo = frame['end']-frame['total']+5
        hi = frame['end']-5
        valid = [j for j,t in enumerate(wall) if lo<=t<=hi and int(rows[j]['read_ns'])<1e6]
        if len(valid)<2 or wall[valid[-1]]-wall[valid[0]] < (hi-lo)*.7:
            print('  Observer did not cover enough of the interval')
            continue
        a,b = valid[0],valid[-1]
        print(f'  Sampled {wall[b]-wall[a]:.2f} ms, max observer gap {max(gaps[a:b]):.2f} ms')
        for task in tasks:
            run,ready = [(int(rows[b][task+k])-int(rows[a][task+k]))/1e6 for k in ('_run','_ready')]
            if min(run,ready)<0:
                raise ValueError('Reversed scheduling counters')
            print(f'  {task:17} ran {run:7.2f} ms, runnable wait {ready:7.2f} ms')


    return rows, tasks


def ready_delays(schedule_data, calls, paired):
    # Include the surrounding samples to allow for delayed schedstat updates.
    # Waits on concurrent threads can overlap, so use the largest individual
    # runnable wait rather than their sum.
    rows,tasks = schedule_data
    clock = [int(r['monotonic_ns']) for r in rows]
    if any(b<=a for a,b in zip(clock,clock[1:])):
        raise ValueError('Non-monotonic observer samples')
    waits = {}
    for i,call in enumerate(calls):
        a = bisect_right(clock, call[10]-2_000_000)-1
        b = bisect_left(clock, call[12]+2_000_000)
        if a<0 or b>=len(rows):
            continue
        waits[i] = max(int(rows[b][k+'_ready'])-int(rows[a][k+'_ready']) for k in tasks)/1e6
    for label,ids in [('all', waits),('repeat successor',paired)]:
        samples = [waits[i] for i in ids if i in waits]
        if samples:
            print(f'  {label} largest worker runnable wait >0.5 ms in {sum(t>.5 for t in samples)}/{len(samples)} '
                  f'windows around XR wait return to submit, median {median(samples):.3f} ms')


def align(root,frames,schedule_data=None):
    # The two clocks have an uncertain fixed offset (file mtime). Check
    # actual intervals rather than interpreting sub-ms absolute differences.
    policy = (root/'xr-policy.txt').read_text().splitlines()
    wait_stage = 'XRUpdate' if 'NOVR_TEST_INPUT_WAIT=1' in policy else 'PlayerSendFrameStarted'
    records = runpy.run_path(str(Path(__file__).with_name('monado-frames.py')))['records']
    start = (root/'measurement-start.txt').stat().st_mtime_ns - int((root/'clock-offset-ns.txt').read_text())
    calls = [f for kind,f in records((root/'monado.pb').read_bytes()) if kind==2 and not f.get(14,0)]
    calls.sort(key=lambda f:f[10])
    ends = [s['xr_end'] for s in frames]
    first = min(range(len(calls)),key=lambda i:abs((calls[i][10]-start)/1e6-ends[0]))
    if first < 2:
        raise ValueError('Need two prior submissions for pipeline timing')
    previous = calls[first-2:first]
    calls = calls[first:first+len(ends)]
    history = previous + calls
    if len(calls)!=len(ends) or any(b[2]!=a[2]+1 or b.get(1,0)!=a.get(1,0) for a,b in zip(history,history[1:])):
        raise ValueError('Missing contiguous runtime frames')
    offsets = [(f[10]-start)/1e6-t for f,t in zip(calls,ends)]
    center = median(offsets)
    residual = [abs(x-center) for x in offsets]
    p99 = quantiles(residual,n=100,method='inclusive')[98]
    if abs(median(offsets)) > 3 or p99>1:
        raise ValueError('Unable to match frame-start stages to runtime waits')
    def diff(a):
        return [y-x for x,y in zip(a,a[1:])]
    waits = [(f[10]-start)/1e6 for f in calls]
    print(f'{wait_stage} end vs XR wait return intervals r={correlation(diff(ends),diff(waits)):.4f}, '
          f'centered timestamp error p99 {p99:.3f} ms')
    hz = next((rate for rate in (90,120) if f'NOVR_SIMULATED_HZ={rate}' in policy), None)
    if hz:
        # A repeat means the next frame was not selected. Its stage times
        # are associations, not proof of which stage caused the delay.
        end = start + round(frames[-1]['end']*1e6)
        slots = sorted((f[4],f[2]) for kind,f in records((root/'monado.pb').read_bytes())
                       if kind == 3 and f.get(1,0) == calls[0].get(1,0))
        successors = [b+1-calls[0][2] for (_,a),(stamp,b) in zip(slots,slots[1:])
                      if a == b and start <= stamp < end]
        # A single delayed submission can span several repeated selections.
        # Include its CPU intervals only once in the medians.
        paired = sorted({i for i in successors if 0<=i<len(calls) and residual[i]<=2})
        if 'NOVR_SUSTAINED=1' in policy and (root/'inland.csv').exists():
            with (root/'inland.csv').open() as stream:
                flags = [int(r['skip']) for r in csv.DictReader(stream)]
            if len(flags)!=len(calls):
                raise ValueError('Incomplete clearance sequence')
            for i in range(45,len(flags)-44):
                if flags[i] == flags[i-1]:
                    continue
                mode = 'clear air' if flags[i] else 'ambient occlusion'
                print(f'Switch to {mode} at sample {i}')
                for name,lo in [('before',i-45),('after',i)]:
                    lag = [(f[12]-f[10])/1e6 for f in calls[lo:lo+45]]
                    late = [j-i for j in paired if lo<=j<lo+45]
                    print(f'  {name} 45 frames, wait return to submit median {median(lag):.2f} '
                          f'max {max(lag):.2f} ms, paired repeat offsets {late}')
        if paired:
            print(f'{hz} Hz distinct repeat successors paired {len(paired)}/{len(set(successors))} '
                  f'from {len(successors)} repeats, medians in ms')
            if schedule_data is not None:
                ready_delays(schedule_data, calls, paired)
            for label,values in [('wait return to submit', [(f[12]-f[10])/1e6 for f in calls]),
                                 ('submit to GPU signal', [(f[13]-f[12])/1e6 for f in calls])] + [
                    (key,[s[key] for s in frames]) for key in
                    (wait_stage, 'FinishFrameRendering','PlayerUpdateCanvases',
                     'ScriptRunBehaviourUpdate','ScriptRunBehaviourLateUpdate','PhysicsFixedUpdate')]:
                print(f'  {label} all {median(values):.2f}, repeat successor {median(values[i] for i in paired):.2f}')
    for i, (s,f,p,q) in enumerate(zip(frames,calls,history[1:],history)):
        if s['total'] < 50:
            continue
        if residual[i] > 2:
            print(f'Long sample {i}, XR wait offset uncertain')
            continue
        print(f"Long sample {i}, {wait_stage} {s[wait_stage]:.2f} ms, "
              f"prediction to wait return {(f[10]-f[9])/1e6:.2f} ms, "
              f"prediction minus N-2 signal {(f[9]-q[13])/1e6:.2f} ms, "
              f"N-2 submit to signal {(q[13]-q[12])/1e6:.2f} ms")
    for slow in [False,True]:
        samples = [(s,f,p,q) for s,f,p,q in zip(frames,calls,history[1:],history)
                   if (s['total']>1000/90)==slow]
        if not samples:
            continue
        stage = mean(s[wait_stage] for s,f,p,q in samples)
        pacing = mean((f[10]-f[9])/1e6 for s,f,p,q in samples)
        print(f'over={slow} n={len(samples)} stage={stage:.3f} prediction to wait return={pacing:.3f} '
              f'remaining={stage-pacing:.3f} ms')
        # SessionFrame timestamps share one clock. The earlier GPU signal
        # can precede Unity's stage entirely. Only count overlapping time.
        gaps = [(f[9]-q[13])/1e6 for s,f,p,q in samples]
        overlaps = [max(0,min((q[13]-f[10])/1e6+s[wait_stage],
                              s[wait_stage]-(f[10]-f[9])/1e6))
                    for s,f,p,q in samples]
        print(f'  prediction after begin N-1 median {median((f[9]-p[11])/1e6 for s,f,p,q in samples):.3f} ms, '
              f'after GPU signal N-2 median {median(gaps):.3f} ms, '
              f'within 1 ms {sum(0<=x<=1 for x in gaps)}/{len(gaps)}, '
              f'estimated mean stage before signal {mean(overlaps):.3f} ms')


def pitch_trial(root, frames):
    marker = root/'pitch-trial.txt'
    if not marker.exists():
        return
    lines = marker.read_text() == 'helper direct direct helper 15'
    if lines:
        print('Verified pitch vertices', int((root/'pitch-lines.txt').read_text()))
    if (not lines and marker.read_text() != 'vertex renderer renderer vertex 15') or len(frames)<60:
        raise ValueError('Unknown or incomplete pitch trial')
    # Complete ABBA cycles only. Omit the first two frames of every block
    # to exclude transient state when the renderer tint is reset.
    blocks = [frames[i+2:i+15] for i in range(0, len(frames)//60*60, 15)]
    indices = [i for i in range(len(blocks)) if i%4 in (0,3)]
    others = [i for i in range(len(blocks)) if i%4 in (1,2)]
    print(f'Pitch trial: {len(blocks)//4} cycles, {len(indices)*13} frames per path')
    keys = ['PlayerUpdateCanvases','ScriptRunBehaviourLateUpdate']
    subsets = [[keys[0]], [keys[1]], keys]
    submit = root/'pitch-submit-ms.txt'
    if lines and submit.exists():
        times = list(map(float, submit.read_text().splitlines()))
        if len(times) != len(frames):
            raise ValueError('Missing pitch submission measurements')
        for frame, ms in zip(frames, times):
            frame['PitchSubmit'] = ms
        subsets.append(['PitchSubmit'])
    for subset in subsets:
        def elapsed(frame):
            return sum(frame[key] for key in subset)
        samples = [[elapsed(s) for i in group for s in blocks[i]] for group in (indices,others)]
        if any(min(group)<=0 for group in samples):
            raise ValueError('Missing trial stage')
        averages = [mean(map(elapsed, block)) for block in blocks]
        gains = [(a+d-b-c)/2 for a,b,c,d in zip(*[iter(averages)]*4)]
        print('+'.join(subset), ('helper -> direct' if lines else 'vertex -> renderer') + ' ms (mean, p95)',
              ' -> '.join(f'({mean(group):.4f}, {quantiles(group,n=100,method="inclusive")[94]:.4f})'
                          for group in samples),
              f'median paired saving {median(gains):.4f}, positive {sum(x>0 for x in gains)}/{len(gains)}')


if __name__ == '__main__':
    root = Path(sys.argv[1])
    frames = read(root)
    report(frames)
    schedule_data = schedule(root,frames)
    pitch_trial(root,frames)
    if frames[0]['xr_end']:
        align(root,frames,schedule_data)
