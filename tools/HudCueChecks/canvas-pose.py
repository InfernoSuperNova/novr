"""Check current-frame child movement on the late-updated world canvas."""
import csv
from pathlib import Path
import sys
import numpy as np
from PIL import Image


def check(root):
    if (root/'exit-code.txt').read_text().strip() != '0':
        raise ValueError('Incomplete player run')
    with (root/'canvas-pose.csv').open() as f:
        samples = list(csv.DictReader(f))
    if [(int(r['step']),int(r['eye'])) for r in samples] != [(i,e) for i in range(4) for e in range(2)]:
        raise ValueError('Missing paired captures')
    failed = 0
    for r in samples:
        step, eye = r['step'], r['eye']
        path, = root.glob(f'pose{step}-eye{eye}-*.png')
        with Image.open(path) as img:
            rgb = np.asarray(img.convert('RGB'))
        h,w,_ = rgb.shape
        y,x = np.nonzero((rgb[:,:,0]>235)&(rgb[:,:,1]<35)&(rgb[:,:,2]>235))
        if len(x)<200:
            raise ValueError(f'Missing marker {path}')
        observed = x.mean()+.5
        target,other = [(float(r[k])+1)*w/2 for k in ('expectedX','otherX')]
        dx,old = observed-target,observed-other
        print(f'Step {step} eye {eye} pixels {len(x)} horizontal error current {dx:+.2f}px opposite {old:+.2f}px')
        failed += abs(dx)>2 or abs(old)<100
    if failed:
        raise ValueError(f'{failed} of {len(samples)} captures missed the current horizontal pose')


if __name__ == '__main__':
    check(Path(sys.argv[1]))
