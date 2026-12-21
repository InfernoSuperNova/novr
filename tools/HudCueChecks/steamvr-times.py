"""Summarize live SteamVR scene records, counting a repeated frame only once."""
import csv
import sys
from collections import Counter
from bisect import bisect_left
from pathlib import Path
from statistics import mean, quantiles

with (Path(sys.argv[1])/'frames.csv').open() as f:
    rows = list(csv.DictReader(f))
if len(rows) < 100 or any(int(b['index']) != int(a['index'])+1
                           for a,b in zip(rows, rows[1:])):
    raise ValueError('Missing frame indices or insufficient timing coverage')
stamps = [float(r['vsync_s']) for r in rows]
duration = stamps[-1]-stamps[0]
if duration < 10 or any(b<a for a,b in zip(stamps,stamps[1:])):
    raise ValueError('Short sample or invalid timestamps')
seen = sum(int(r['presents'])>0 for r in rows[:-1])
print(f'{duration:.3f}s, {len(rows)} records, {seen/duration:.2f} distinct presented records/s')
print('Presents per record',Counter(int(r['presents']) for r in rows))
print('Mis-presented and dropped counts',*(sum(int(r[k]) for r in rows) for k in ('missed','dropped')))
print('Motion smoothing flags',sum(bool(int(r['flags'])&8) for r in rows))
for key in ['pre_ms','post_ms','total_ms','compositor_ms','client_ms']:
    values = [float(r[key]) for r in rows]
    q = quantiles(values,n=100,method='inclusive')
    print(f'{key} mean {mean(values):.3f} p50/95/99 {q[49]:.3f} {q[94]:.3f} {q[98]:.3f}')

# Use full one-second windows for short-term delivery, not inverse GPU times.
shown = [stamp for stamp, r in zip(stamps,rows) if int(r['presents'])>0]
rates = [bisect_left(shown,t+1)-bisect_left(shown,t)
         for t in (stamps[0]+i/10 for i in range(int((duration-1)*10)+1))]
print(f'Rolling 1s presented records min/max {min(rates)}/{max(rates)}')
if 'elevation' in rows[0]:
    print('Headset elevation counts', Counter(r['elevation'] for r in rows))
    for band in ('down','level','up'):
        samples = [float(r['pre_ms']) for r in rows if r['elevation']==band]
        if len(samples) < 60:
            continue
        q = quantiles(samples,n=100,method='inclusive')
        print(f'{band} pre_ms n={len(samples)} mean {mean(samples):.3f} p50/95 {q[49]:.3f} {q[94]:.3f}')
