"""Summarize live SteamVR scene records, counting a repeated frame only once."""
import csv
import argparse
import math
import re
from collections import Counter
from bisect import bisect_left
from pathlib import Path
from statistics import mean, quantiles

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('root',type=Path)
parser.add_argument('--flight',action='store_true',help='Require a completed 60s game capture')
args = parser.parse_args()
with (args.root/'frames.csv').open() as f:
    rows = list(csv.DictReader(f))
status = args.root/'status.txt'
lines = status.read_text().splitlines() if status.exists() else []
flight = args.flight or 'flight requested=60s' in lines
if flight:
    scene = re.fullmatch(r'scene pid=([1-9]\d*) refresh=([\d.]+) Hz',lines[0] if lines else '')
    if (not scene or 'flight requested=60s' not in lines or
            f'complete records={len(rows)}' not in lines or float(scene[2]) <= 0):
        raise ValueError('Missing completed 60s game capture or mismatched record count')
    print(scene[0])
elif any(line.startswith(('interrupted ', 'Missed record')) for line in lines):
    raise ValueError('Interrupted capture')
if len(rows) < 100 or any(int(b['index']) != int(a['index'])+1
                           for a,b in zip(rows, rows[1:])):
    raise ValueError('Missing frame indices or insufficient timing coverage')
stamps = []
jitter = 0
for row in rows:
    stamp = round(float(row['vsync_s'])*1_000_000_000)
    if stamp < 0 or any(int(row[k]) < 0 for k in ('presents','missed','dropped','flags')):
        raise ValueError('Invalid timing record')
    if stamps and stamp < stamps[-1]:
        # Vsync references for adjacent records can coincide with slight jitter.
        if stamps[-1]-stamp > 20_000:
            raise ValueError('Reversed compositor timestamps')
        stamp = stamps[-1]
        jitter += 1
    stamps.append(stamp)
if jitter:
    print(f'Clamped {jitter} vsync reversals of at most 20 microseconds')
second = 1_000_000_000
span = stamps[-1]-stamps[0]
if span < (60 if flight else 10)*second:
    raise ValueError('Short sample or invalid timestamps')
if flight:
    span = 60*second
duration = span/second
# Use the same half-open interval for every metric, excluding the end marker.
end = bisect_left(stamps, stamps[0]+span)
rows, stamps = rows[:end], stamps[:end]
if len(rows)<2:
    raise ValueError('Insufficient records inside sample')
seen = sum(int(r['presents'])>0 for r in rows)
print(f'{duration:.3f}s, {len(rows)} records, {seen/duration:.2f} distinct presented records/s')
print('Extra presentations',sum(max(0,int(r['presents'])-1) for r in rows))
print('Presents per record',Counter(int(r['presents']) for r in rows))
print('Mis-presented and dropped counts',*(sum(int(r[k]) for r in rows) for k in ('missed','dropped')))
print('Motion smoothing flags',sum(bool(int(r['flags'])&8) for r in rows))
for key in ['pre_ms','post_ms','total_ms','compositor_ms','client_ms']:
    values = [float(r[key]) for r in rows]
    if not all(math.isfinite(v) and v >= 0 for v in values):
        raise ValueError(f'Invalid {key}')
    q = quantiles(values,n=100,method='inclusive')
    print(f'{key} mean {mean(values):.3f} p50/95/99 {q[49]:.3f} {q[94]:.3f} {q[98]:.3f}')

# Use full one-second windows for short-term delivery, not inverse GPU times.
shown = [stamp for stamp, r in zip(stamps,rows) if int(r['presents'])>0]
rates = [bisect_left(shown,t+second)-bisect_left(shown,t)
         for t in range(stamps[0],stamps[0]+span-second+1,second//10)]
print(f'Rolling 1s presented records min/max {min(rates)}/{max(rates)}')
print(f'First lowest window +{rates.index(min(rates))/10:.1f}s, '
      f'{sum(x>90 for x in rates)}/{len(rates)} above 90')
if flight and float(scene[2]) <= 90:
    print('Refresh at or below 90 Hz cannot demonstrate sustained delivery above 90 FPS.')
if 'elevation' in rows[0]:
    print('Headset elevation counts', Counter(r['elevation'] for r in rows))
    for band in ('down','level','up'):
        samples = [float(r['pre_ms']) for r in rows if r['elevation']==band]
        if len(samples) < 60:
            continue
        q = quantiles(samples,n=100,method='inclusive')
        print(f'{band} pre_ms n={len(samples)} mean {mean(samples):.3f} p50/95 {q[49]:.3f} {q[94]:.3f}')
