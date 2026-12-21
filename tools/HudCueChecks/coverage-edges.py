"""Estimate the cost in coverage of eroding the opaque cockpit silhouette.

This uses the isolated cockpit alpha, not the world depth buffer. Differences
near the edge are candidates for mitigation, not proof of temporal shimmer.
"""
import sys
from pathlib import Path

import numpy as np
from PIL import Image


def shrink(mask):
    # Treat samples beyond the image as clamped. A screen edge alone
    # doesn't constitute a boundary between the cockpit and the world.
    core = mask.copy()
    for axis in (0, 1):
        a = np.swapaxes(core, 0, axis)
        src = a.copy()
        a[1:] &= src[:-1]
        a[:-1] &= src[1:]
    return core


def measure(root, eye):
    def rgb(mode):
        filename, = root.glob(f'{mode}-eye{eye}-*.png')
        with Image.open(filename) as im:
            return np.asarray(im.convert('RGB'), dtype=np.int16)

    ref, repeat = rgb('reference'), rgb('reference2')
    lo, hi = np.minimum(ref, repeat), np.maximum(ref, repeat)
    del ref, repeat
    def changed(mode):
        pixel = rgb(mode)
        return np.maximum(lo-pixel, pixel-hi).max(axis=2) > 5

    both = changed('skip') & changed('skip2')
    alpha = np.fromfile(root / f'opaque-eye{eye}.f16', '<f2').reshape(both.shape)
    solid = alpha == 1
    core, outside = shrink(solid), shrink(~solid)
    edge = ~(core | outside)
    second = ~(shrink(core) | shrink(outside))
    print(root.parent.name, eye, f'opaque={solid.mean():.4%}', f'loss={(solid & ~core).mean():.4%}',
          f'changed={both.sum()}', f'inner1={(both & solid & edge).sum()}',
          f'outer1={(both & ~solid & edge).sum()}', f'within2={(both & second).sum()}',
          f'partial={(both & (alpha > 0) & (alpha < 1)).sum()}')


if __name__ == '__main__':
    for directory in sys.argv[1:]:
        for eye in (0, 1):
            measure(Path(directory), eye)
