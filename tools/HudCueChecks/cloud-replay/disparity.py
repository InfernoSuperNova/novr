"""Parallel-eye disparity from stock reversed-Z samples at cloud-grid centres."""
import argparse
from pathlib import Path

import numpy as np

parser = argparse.ArgumentParser()
parser.add_argument("results", type=Path)
parser.add_argument("--ipd-mm", type=float, required=True)
parser.add_argument("--horizontal-scale", type=float, required=True, help="horizontal projection focal scale")
args = parser.parse_args()
factor = args.ipd_mm * .001 * args.horizontal_scale * 3036 / 2


def capture(mode, eye):
    data = np.fromfile(args.results / mode / f"clip{eye}.bin", "<f4")
    near, far = data[:2]
    z, alpha = data[2:].reshape(759, 759, 2).transpose(2, 0, 1)
    if not (0 < near < far and np.all((z >= 0) & (z <= 1))):
        raise ValueError("Expected valid depth")
    return z, alpha, factor * (1/far + z * (1/near - 1/far))


for eye in range(2):
    z, alpha, disparity = capture("reference", eye)
    geometry = z > 0
    print(f"eye {eye}, sky {100*(~geometry).mean():.2f}%")
    for limit in (1, .5, .25, .1):
        small = disparity < limit
        print(f"below {limit}px beyond {factor/limit:.1f}m, "
              f"including sky {100*small.mean():.2f}%, geometry only {100*small[geometry].mean():.2f}%")
    if (args.results / 'phase0').exists():
        sky = (~geometry[:758, :758]).reshape(379, 2, 379, 2).all(axis=(1, 3))
        def subset(image, phase):
            return image[phase%2:758:2, phase//2:758:2][sky]
        for phase in range(4):
            samples = subset(capture(f"phase{phase}", eye)[1], phase)
            errors = [np.abs(samples - subset(alpha, p)).mean() for p in range(4)]
            print(f"phase {phase} sky alpha MAE", np.round(errors, 6))
            if not all(errors[phase] < errors[p] for p in range(4) if p != phase):
                raise ValueError("Fresh cloud rays do not match the requested phase")
