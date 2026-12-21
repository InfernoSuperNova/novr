"""Offline estimate of stereo opaque shading reuse in a parallel-eye fixture."""
import argparse
from pathlib import Path

import numpy as np


def capture(path):
    w, h = map(int, np.fromfile(path, '<i4', 2))
    if (w, h) != (3036, 3036):
        raise ValueError("Expected the full stereo benchmark size")
    eyes = np.memmap(path, mode='r', offset=8, dtype=[
        ('vp', '<f4', (4, 4)), ('rgba', '<f2', (h, w, 4)), ('depth', '<f4', (h, w))])
    if len(eyes) != 2:
        raise ValueError("Missing stereo views")
    vp = eyes['vp'].astype('d')
    if not np.allclose(vp[0, :, :3], vp[1, :, :3], atol=1e-6):
        raise ValueError('Use full reprojection for asymmetric frusta')
    baseline = (vp[0, :, 3]-vp[1, :, 3])[[0, 1, 3]]
    if np.max(np.abs(baseline[1:])) > .001 or not .04 < baseline[0] < .1:
        raise ValueError(f'Unexpected eye translation {baseline}')
    # Unity NDC z is -1 at near and +1 at far, captured device z is reversed.
    slope = (vp[:, 2, :3]*vp[:, 3, :3]).sum(axis=1)
    bias = vp[:, 2, 3] - slope*vp[:, 3, 3]
    raw = eyes['depth']
    if not (np.all(bias < 0) and np.all(slope > 1) and np.all((raw >= 0) & (raw <= 1))):
        raise ValueError('Expected perspective reversed depth')
    inv = (1-slope.astype('f')[:, None, None]-2*raw)/bias.astype('f')[:, None, None]
    return eyes, inv, float(baseline[0]*w/2)


def erode(mask):
    m = np.zeros_like(mask)
    m[:, 1:-1] = mask[:, :-2] & mask[:, 1:-1] & mask[:, 2:]
    m[1:-1] &= m[:-2] & m[2:]
    m[[0, -1]] = False
    return m


def display(x):
    # Bounded preview for comparing linear HDR samples, not the game's post.
    return 255*np.sqrt(x/(1+x))


def left_contrast(rgb):
    # Estimate variation in a 3x3 footprint using only the completed left
    # eye. Keep high contrast foliage and other edges independently shaded.
    variation = np.zeros(rgb.shape[:2], 'f')
    for channel in range(3):
        value = display(rgb[...,channel].astype('f'))
        lo, hi = value.copy(), value.copy()
        for axis in (0,1):
            a, b, c = (np.swapaxes(v,0,axis) for v in (lo,hi,value))
            if axis:
                c = a.copy()
            a[1:-1] = np.minimum(a[1:-1],np.minimum(c[:-2],c[2:]))
            c = b.copy()
            b[1:-1] = np.maximum(b[1:-1],np.maximum(c[:-2],c[2:]))
        np.maximum(variation, hi-lo, out=variation)
    return variation


def compare(path):
    eyes, inv, factor = capture(path)
    l, r = inv
    valid = eyes['depth'] > 0
    print(path.name, 'forward', eyes['vp'][1, 3, :3].round(3), '1px at', round(factor, 2), 'm')
    print('right geometry', round(valid[1].mean()*100, 2), '%')
    contrast = left_contrast(eyes["rgba"][0])
    # Panel depth-only draw leaves red-only pixels in this fixture. This
    # is a diagnostic proxy for coverage, never a runtime material test.
    rgb = eyes['rgba']
    panel = (rgb[...,0]>0) & (rgb[...,1]==0) & (rgb[...,2]==0)
    for distance in (250, 500, 1000):
        far = valid & (inv <= 1/distance)
        both = far[0] & far[1]
        consistent = both & (np.abs(l-r) < .02*r)
        safe = erode(consistent)
        y, x = np.nonzero(safe)
        if not len(y):
            raise ValueError("No eligible geometry")
        left = eyes['rgba'][0, y, x, :3].astype('f')
        right = eyes['rgba'][1, y, x, :3].astype('f')
        if not (np.isfinite(left).all() and np.isfinite(right).all() and right.std() > .001):
            raise ValueError("Missing opaque color")
        # Right pixel projected into left lies slightly to the right.
        weight = (factor*r[y,x])[:,None]
        shifted = left + weight*(eyes['rgba'][0,y,x+1,:3].astype('f') - left)
        print(f"{distance}m: right far {far[1].mean():.2%}, right-only {(far[1]&~far[0]).mean():.2%}, "
              f"depth mismatch {(both&~consistent).mean():.2%}, interior {safe.mean():.2%}, "
              f"whole 4x4 blocks {safe.reshape(759,4,759,4).all(axis=(1,3)).mean():.2%}")
        if distance == 500:
            # Only left color, two depth maps and projection above this line.
            # Right color serves exclusively as held-out ground truth.
            usable = erode(~panel[0])
            # The right panel covers the final image. Report separately how
            # many selected pixels are hidden and exclude them from scoring.
            exposed = erode(~panel[1])
            for cap in (256, 32, 16):
                keep = usable & safe & (contrast < cap)
                selection = (keep & exposed)[y,x]
                error = np.max(np.abs(display(shifted[selection])-display(right[selection])),axis=1)
                print(f"  cap {cap}: reuse {keep.mean():.2%} exposed {(keep & exposed).mean():.2%} whole4 {keep.reshape(759,4,759,4).all(axis=(1,3)).mean():.2%} "
                      f"mean {error.mean():.3f} p99 {np.percentile(error,99):.3f} >5 {np.mean(error>5):.3%} >20 {np.mean(error>20):.3%}")
        for name, estimate in [('copy',left),('reproject',shifted)]:
            err = np.max(np.abs(display(estimate)-display(right)),axis=1)
            print(f"  {name} mean {err.mean():.3f}, p99 {np.percentile(err,99):.3f}, "
                  f">5 {np.mean(err>5):.3%}, >20 {np.mean(err>20):.3%}")


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('results', type=Path)
    root = parser.parse_args().results
    for i in range(3):
        compare(root / f'world-{i}.bin')
