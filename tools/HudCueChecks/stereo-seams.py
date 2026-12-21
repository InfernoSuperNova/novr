"""Measure repeatable coverage errors in moving, pose-matched D3D11 cockpit regions."""
import csv
import sys
from pathlib import Path

import numpy as np
from PIL import Image


def measure(root):
    with (root/'seams.csv').open() as f:
        rows = list(csv.DictReader(f))
    passes = 6 if any(r['pass']=='4' for r in rows) else 4
    layers = root/'seam-layers.txt'
    interior = layers.exists()
    if interior and (passes != 6 or layers.read_text() != 'off interior interior off both exterior'):
        raise ValueError('Unknown coverage layer order')
    if len(rows) != 50*passes or (root/'exit-code.txt').read_text().strip() != '0':
        raise ValueError('Need a complete stereo sweep')
    if (root/'seam-matrices.csv').exists():
        with (root/'seam-matrices.csv').open() as f:
            matrices = list(csv.DictReader(f))
        covered = {int(r['frame']) for r in rows if r['pass'] in ('1','2','4','5')}
        samples = [r for r in matrices if int(r['frame']) in covered]
        if len(samples)!=100*(passes-2) or {(int(r['frame']),int(r['eye'])) for r in samples} != {
                (frame,eye) for frame in covered for eye in (0,1)}:
            raise ValueError(f'Incomplete coverage matrix trace ({len(samples)}/{100*(passes-2)})')
        for key in ('viewDelta','projectionDelta','clipDelta'):
            values = np.array([float(r[key]) for r in samples])
            if not np.isfinite(values).all():
                raise ValueError('Invalid matrix trace')
            print(f'{key} nonzero {np.count_nonzero(values)}/{len(samples)}, max {values.max():.7g}')
    defects = positive = 0
    for view in (1,2):
        subset = [r for r in rows if int(r['view'])==view]
        if [(int(r['pass']),int(r['step'])) for r in subset] != [(i,j) for i in range(passes) for j in range(25)]:
            raise ValueError('Unexpected sweep steps')
        frames = np.array([int(r['frame']) for r in subset]).reshape(passes,25)
        pose = np.array([[float(r[k]) for k in ('dx','dy','dz')] for r in subset]).reshape(passes,25,3)
        sweep = np.degrees(2*np.arcsin(np.linalg.norm(np.diff(pose[0],axis=0),axis=1)/2))
        if not (np.all(np.diff(frames,axis=1)==1) and np.all(pose==pose[0]) and
                np.all((sweep>.014)&(sweep<.023))):
            raise ValueError(f'Invalid repeated pose trajectory {sweep}')
        for eye in (0,1):
            def load(index,step):
                file, = root.glob(f'seam-{index}-{view}-{step}-eye{eye}-*.png')
                with Image.open(file) as image:
                    if image.size != (512,512):
                        raise ValueError('Expected 512px seam region')
                    return np.asarray(image.convert('RGB'),dtype=np.int16)[::-1]
            counts,peaks,dark,transitions,noise,changes = [],[],[],[],[],[]
            prev = None
            matched = [0,0]
            introduced = [0,0]
            for step in range(25):
                a,b,c,d = [load(i,step) for i in range(4)]
                error = ((b-a)+(c-d))*.5
                static = np.maximum(abs(a-d),abs(b-c)).max(axis=2)<=5
                peak = abs(error).max(axis=2)
                hits = static & (peak>20)
                if passes==6:
                    controls = []
                    for index in (0,1):
                        only = load(4+index,step)
                        controls.append(only)
                        matched[index] += (hits & (abs(only-b).max(axis=2)<=5)).sum()
                        introduced[index] += (static & ~hits & (abs(only-a).max(axis=2)>20)).sum()
                    if interior:
                        both,exterior = controls
                        positive += (static & (abs(both-a).max(axis=2)>20) &
                                     (abs(both-exterior).max(axis=2)<=5)).sum()
                counts.append(hits.sum())
                peaks.append(peak[static].max())
                dark.append((hits & (error.mean(axis=2)<0)).sum())
                noise.append((~static).sum())
                changes.append(np.max(abs(a - prev[0])) if prev else 0)
                if prev:
                    # Screen-fixed difference of moving edges in the two paths.
                    mask = static & prev[1]
                    transitions.append((mask & (abs(error-prev[2]).max(axis=2)>20)).sum())
                prev = a,static,error
            if max(changes)<10:
                raise ValueError('No visible movement')
            print(f'view {view} eye {eye} | >20 per step {min(counts)}..{max(counts)}, '
                  f'peak {max(peaks):.1f}/255 at step {np.argmax(peaks)}, '
                  f'dark {sum(dark)}/{sum(counts)}, repeat noise >5 {sum(noise)}, '
                  f'max successive change >20 {max(transitions)} pixels')
            print('  counts',*counts)
            if passes==6:
                print('  both,14' if interior else '  layers 3,14','reproduced',*matched,'additional',*introduced)
            defects += sum(counts)
    if interior:
        print(f'Interior-only >20 samples {defects}, both-layer differences reproduced by layer 14 alone {positive}')
        if positive==0 or defects:
            raise ValueError('Missing positive control or persistent interior coverage error')


if __name__ == '__main__':
    measure(Path(sys.argv[1]))
