"""Separate tree geometry from other opaque detail with a frozen draw control."""
import argparse
from pathlib import Path
import runpy
import numpy as np

helpers = runpy.run_path(str(Path(__file__).with_name('world-pair.py')))
capture, display, erode = (helpers[k] for k in ('capture','display','erode'))


def compare(root):
    (full, inv, factor), (bare, other, _), (repeat, again, _) = (
        capture(root / f'world-{i}.bin') for i in range(3))
    for control in (bare, repeat):
        if not np.allclose(full['vp'],control['vp'],rtol=0,atol=1e-5):
            raise ValueError(f"Camera changed {np.abs(full['vp']-control['vp']).max()}")
    # Require a nearer surface in both tree-enabled depth passes. This
    # excludes shadows and ambiguous sky/ground colour changes.
    tree = (np.minimum(inv,again) > other*1.001) & (full['depth']>0) & (repeat['depth']>0)
    print('tree coverage', tree.mean(axis=(1,2)), 'control drift', ((inv>again*1.001)|(again>inv*1.001)).mean())
    far = (inv <= .002) & (full['depth'] > 0)
    both = far.all(axis=0)
    consistent = both & (np.abs(inv[0]-inv[1]) < .02*inv[1])
    safe = erode(consistent)
    contrast = helpers['left_contrast'](full['rgba'][0])
    for label, mask in [('tree',tree[1]), ('other',~tree.any(axis=0))]:
        area = mask & far[1]
        print(label, 'beyond 500m', area.sum(), 'same class', (mask & far[1] & (tree[0]==tree[1])).sum()/area.sum())
        for name, select in [('both far',both),('depth',safe),('contrast',safe & (contrast<16))]:
            y,x = np.nonzero(area & select)
            if not len(x): raise ValueError("Empty comparison")
            left = full['rgba'][0,y,x,:3].astype('f')
            right = display(full['rgba'][1,y,x,:3].astype('f'))
            control = display(repeat['rgba'][1,y,x,:3].astype('f'))
            p = (factor*inv[1,y,x])[:,None]
            estimate = display(left+p*(full['rgba'][0,y,np.minimum(x+1,3035),:3].astype('f')-left))
            err = np.abs(estimate-right).max(axis=1)
            print(f"{name}: kept {len(x)/area.sum():.2%}, mean {err.mean():.3f}, p99 {np.percentile(err,99):.3f}, "
                  f">5 {np.mean(err>5):.3%}, >20 {np.mean(err>20):.3%}, control >5 {np.mean(np.abs(control-right).max(axis=1)>5):.3%}")
    return full,inv,tree


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('results', type=Path)
    compare(parser.parse_args().results)
