"""Replay same-frame left-eye clouds in the right eye for matched frusta."""
import argparse
from pathlib import Path

import numpy as np

from history import N, load


def compare(root):
    poses, images = load(root)
    vp = poses['vp']
    if not np.allclose(vp[:, 0, :, :3], vp[:, 1, :, :3], atol=1e-6):
        raise ValueError("Different eye projections require a direction remap")
    baseline = np.linalg.solve(vp[:, :, [0, 1, 3], :3],
                               -vp[:, :, [0, 1, 3], 3:4])
    ipd = np.linalg.norm(baseline[:, 0] - baseline[:, 1], axis=1).ravel()
    if not np.all((ipd > .04) & (ipd < .09)):
        raise ValueError("Expected distinct stereo origins")
    focal = N * .5 * np.linalg.norm(np.cross(vp[:, 0, 0, :3], vp[:, 0, 3, :3]), axis=1)
    print(f"Median IPD {1000*np.median(ipd):.2f} mm, one cloud texel at {np.median(ipd*focal):.2f} m")
    # Unity non-GPU projection has near/far NDC -1/+1. The captured
    # D3D11 depth is reversed, so recover inverse view depth per eye.
    w = vp[:, :, 3, :]
    z = vp[:, :, 2, :]
    slope = (z[:, :, :3] * w[:, :, :3]).sum(axis=2)
    bias = z[:, :, 3] - slope*w[:, :, 3]
    if not ((slope > 1) & (bias < 0)).all():
        raise ValueError("Expected perspective projection")
    inv_depth = (1 - 2*images['depth'] - slope[..., None, None])/bias[..., None, None]
    shift = inv_depth * (4*focal*ipd)[:, None, None, None]
    sky = images['depth'] == 0
    for threshold in (1., .25, .1):
        small = (shift < threshold) | sky
        share = small.mean(axis=(2,3))*100
        print(f"Below {threshold}px or sky: {share.min():.2f}-{share.max():.2f}% per view, "
              f"sky {sky.mean()*100:.2f}%, distant geometry {100*(small & ~sky).mean():.2f}%")
    diff = np.abs(images[:, 0]['rgba'].astype('f') - images[:, 1]['rgba'].astype('f'))
    if not np.isfinite(diff).all():
        raise ValueError("Invalid cloud samples")
    shared = sky.all(axis=1)
    # Exclude a one-cloud-texel border around either eye's geometry.
    padded = np.pad(shared, ((0,0), (1,1), (1,1)), constant_values=False)
    inner = np.logical_and.reduce([padded[:, y:y+N, x:x+N] for y in range(3) for x in range(3)])
    print(f"Interior sky {100*inner.mean():.2f}% of the right eye's ray grid")
    for label, mask in [('shared sky', shared), ('interior sky', inner), ('mixed coverage', sky[:, 0] != sky[:, 1]),
                        ('both geometry', ~sky.any(axis=1))]:
        values = diff[mask]
        if len(values):
            alpha = values[:, 3]
            print(f"{label}: {len(values)} samples, alpha mean {alpha.mean():.6f}, "
                  f"p99 {np.percentile(alpha,99):.6f}, max {alpha.max():.6f}, "
                  f"alpha > .05 {np.count_nonzero(alpha > .05)}, "
                  f"RGB max-channel p99 {np.percentile(values[:, :3].max(axis=1),99):.6f}")


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('results', type=Path)
    compare(parser.parse_args().results)
