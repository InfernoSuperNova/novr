"""Attribute stereo opaque GPU changes between adjacent full frames. No FPS."""
from collections import defaultdict
import csv
from pathlib import Path
from statistics import median
import sys


def analyze(root):
    policy = (root/'xr-policy.txt').read_text().splitlines()
    depth = 'NOVR_WORLD_COSTS=depth' in policy
    solar = 'NOVR_WORLD_COSTS=solar' in policy
    if (root/'exit-code.txt').read_text().strip() != '0' or not (depth or solar or 'NOVR_WORLD_COSTS=1' in policy):
        raise ValueError('Expected completed diagnostic workload')
    with (root/'world-costs.csv').open() as f:
        states = list(csv.DictReader(f))
    frames = defaultdict(dict)
    keys = ('us', 'primitives', 'vs', 'ps')
    with (root/'gpu-coverage.csv').open() as f:
        for row in csv.DictReader(f):
            pair = frames[int(row['frame'])]
            eye = int(row['eye'])
            if eye not in (0,1) or eye in pair or row['region'] != 'full':
                raise ValueError('Unexpected eye or clipping')
            pair[eye] = [float(row[k]) for k in keys]
    if [int(s['frame']) for s in states] != list(frames) or any(len(pair) != 2 for pair in frames.values()):
        raise ValueError('World state and GPU timestamps disagree')
    rows = defaultdict(list)
    for index in range(0,len(states)-2,3):
        group = states[index:index+3]
        first, test, last = group
        kind = test['group']
        if first['group'] != 'full' or last['group'] != 'full':
            raise ValueError('Missing full controls')
        values = []
        for i,s in enumerate(group):
            if int(s['frame']) != int(first['frame'])+i or int(s['trees']) < 1 or (
                    (int(s['hidden']) > 0) != (s['group'] not in ('full','placebo','trees','depth'))):
                raise ValueError('Invalid sample')
            pair = frames[int(s['frame'])]
            values.append([x+y for x,y in zip(pair[0],pair[1])])
        yaw = [float(s['yaw']) for s in group]
        if any(abs((y-yaw[1]+180)%360-180)>3 for y in yaw):
            raise ValueError('Unexpected head movement within triplet')
        delta = [(a+c)*.5-b for a,b,c in zip(*values)]
        rows[kind].append((delta,yaw[1],(values[0][0]+values[2][0])*.5))
    print('Near terrain depth prepass, positive deltas indicate savings.' if depth else 'Solar mesh partition, diagnostic only.' if solar else 'Net reduction when omitted, including changes to overdraw. Diagnostic only.')
    print('group     n    full_us    min_us median_us   max_us     triangles       VS        PS')
    for kind in ('placebo','depth') if depth else ('placebo','split') if solar else ('placebo','trees','scenery','solar','near','far'):
        tests = rows[kind]
        if len(tests)<4:
            raise ValueError(f'Too few samples for {kind}')
        us = [d[0] for d,_,_ in tests]
        print(f'{kind:9} {len(tests)} {median(c for _,_,c in tests):10.1f} {min(us):9.1f} {median(us):9.1f} {max(us):9.1f}',
              *(f'{median(d[i] for d,_,_ in tests):10.0f}' for i in range(1,4)))
        print('  yaw, delta us', ' '.join(f'{y:.0f}°/{d[0]:.0f}' for d,y,_ in tests))


if __name__ == '__main__':
    analyze(Path(sys.argv[1]))
