"""Summarize Nsight Graphics throughput samples from the isolated cockpit fixture."""
from collections import defaultdict
import csv
import math
from pathlib import Path
from statistics import median
import sys

METRICS = ('gr__cycles_active', 'sm__throughput', 'l1tex__throughput', 'lts__throughput',
           'dramc__throughput', 'raster__throughput', 'WorldPipe_throughput', 'ScreenPipe_throughput')


def rows(path):
    with path.open(newline='', encoding='utf-8-sig') as stream:
        yield from csv.reader(stream, delimiter='\t')


def summarize(root, require_labels=True):
    out = root / 'ngfx'
    folder = out / 'BASE_UNLOCKED'
    trace, = out.glob('*.ngfx-gputrace')
    start = (root / 'measurement-start.txt').stat().st_mtime
    if not 0 < trace.stat().st_mtime - start < 30 or 'gear deployed False' not in (root / 'mission-progress.txt').read_text():
        raise ValueError('Trace export outside airborne window')
    if (root / 'exit-code.txt').read_text().strip() != '0':
        raise ValueError('Profiler returned an error')
    frame, = rows(folder / 'FRAME.xls')
    if frame[0] != 'GPU frame time' or len(frame) < 6:
        raise ValueError('Missing complete frames')
    # The first and last frame may each contain only part of a stereo pair.
    times = list(map(float, frame[2:-1]))
    if not all(math.isfinite(t) and t > 0 for t in times):
        raise ValueError('Invalid frame interval')
    counters = {key.split('.avg.')[0].split('.')[-1]: values[1:-1]
                for key,*values in rows(folder / 'GPUTRACE_FRAME.xls')
                if key.endswith('.avg.pct_of_peak_sustained_elapsed')}
    print(f'{len(times)} interior frames, median {median(times):.3f} ms. Profiled, exclude from delivery.')
    print('Hardware counters, median percent of sustained peak over elapsed cycles')
    for key in METRICS:
        data = list(map(float, counters[key]))
        if len(data) != len(times) or not all(map(math.isfinite,data)):
            raise ValueError(f'Missing counter values for {key}')
        print(f'{key:28} {median(data):6.2f}')
    regimes = rows(folder / 'GPUTRACE_REGIMES.xls')
    header = next(regimes)
    # DXVK records separate command buffers for each frame. Nsight may
    # repeat a single regime across all frame columns. Count that row once.
    indices = [[i for i,h in enumerate(header) if h.endswith(key+'.avg.pct_of_peak_sustained_elapsed')]
               for key in METRICS[1:6]]
    groups = defaultdict(list)
    labels = defaultdict(list)
    for row in regimes:
        if len(row) != len(header):
            raise ValueError('Truncated regime')
        name = row[0].split('/')[-1]
        target = None
        if '(0: _' in name and ' pass ' in name:
            target = name.split('(0: _',1)[1].split('_')[0]
        elif not name.startswith(('NOVR 0 ', 'NOVR 1 ')):
            continue
        values = []
        for columns in indices:
            vals = [float(row[i]) for i in columns if row[i] and math.isfinite(float(row[i]))]
            if vals:
                values.append(median(vals))
        if len(values) == len(indices):
            if target:
                groups[target].append(values)
            else:
                labels[name[5:]].append(values)
    if require_labels:
        for eye in range(2):
            for name in ('world DrawObjectsPass opaque', 'cockpit DrawObjectsPass', 'cockpit FinalBlitPass'):
                if not labels.get(f'{eye} {name}'):
                    raise ValueError(f'Missing Unity marker for eye {eye} {name}')
    if labels:
        print('Unity marker                     rows      SM   L1Tex      L2    DRAM  raster')
        for label, samples in sorted(labels.items()):
            print(f'{label:33} {len(samples):3}', *(f'{median(col):7.2f}' for col in zip(*samples)))
    if groups:
        print('Target                       rows      SM   L1Tex      L2    DRAM  raster')
        for target, samples in sorted(groups.items()):
            print(f'{target:28} {len(samples):4}', *(f'{median(col):7.2f}' for col in zip(*samples)))
    else:
        print('Frame counters only. No labelled render targets.')


if __name__ == '__main__':
    summarize(Path(sys.argv[1]))
