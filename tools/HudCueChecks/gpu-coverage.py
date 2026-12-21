"""Compare D3D11 opaque world draws in simultaneous stereo pairs, never FPS."""
import csv
from collections import defaultdict
from pathlib import Path
from statistics import mean, median
import sys


def analyze(root):
    frames = defaultdict(dict)
    with (root/'gpu-coverage.csv').open() as f:
        for row in csv.DictReader(f):
            eyes = frames[int(row['frame'])]
            eye = int(row['eye'])
            if eye not in (0, 1) or eye in eyes:
                raise ValueError("Unexpected stereo sequence")
            eyes[eye] = row
    pairs = defaultdict(list)
    for eyes in frames.values():
        if len(eyes) != 2 or 'full' not in [r['region'] for r in eyes.values()]:
            raise ValueError("Missing paired control")
        for eye, draw in eyes.items():
            other = eyes[1-eye]
            if other['region'] == 'full':
                pairs[draw['region'], eye].append((draw, other))
    print('Diagnostic frames with missing pixels. Opaque world pass only.')
    print('region eye pairs  mean_us control_us delta_us median_delta    IA%    VS% clip_in% clip_out%    PS%')
    for region in ('full','left','right','pixel'):
        for eye in range(2):
            samples = pairs[region,eye]
            if len(samples) < 8:
                raise ValueError(f'Insufficient {region} pairs for eye {eye}')
            def avg(key, index):
                return mean(float(pair[index][key]) for pair in samples)
            delta = [float(d['us'])-float(c['us']) for d,c in samples]
            ratios = [100*avg(k,0)/avg(k,1) for k in ('primitives','vs','clip_in','clip_out','ps')]
            print(f"{region:6} {eye:3} {len(samples):5} {avg('us',0):8.1f} {avg('us',1):10.1f} "
                  f"{mean(delta):8.1f} {median(delta):12.1f}", *(f'{x:7.2f}' for x in ratios))


if __name__ == '__main__':
    analyze(Path(sys.argv[1]))
