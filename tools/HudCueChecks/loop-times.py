"""Attribute elapsed time on the Unity main loop, including nested callbacks."""
import csv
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



def align(root,frames):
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
    pitch_trial(root,frames)
    if frames[0]['xr_end']:
        align(root,frames)
