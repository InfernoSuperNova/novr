"""Summarize moving headset sweeps with the aircraft fixed in place."""
import csv
import re
import sys
from collections import defaultdict
from pathlib import Path
from statistics import mean


def report(root):
    if (root / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Player test failed")
    samples = defaultdict(list)
    with (root / "tree-counts.csv").open() as f:
        for row in csv.DictReader(f):
            count, capacity = int(row["instances"]), int(row["capacity"])
            if not 0 <= count <= capacity or capacity == 0:
                raise ValueError("Invalid tree buffer count")
            samples[row["renderer"]].append(count / capacity)
    if not samples:
        raise ValueError("No draw argument samples")
    for renderer, ratios in samples.items():
        print(f"Renderer {renderer}, {len(ratios)} samples, peak utilization {max(ratios):.1%}")
    if not any(max(ratios) > 0 for ratios in samples.values()):
        raise ValueError("No visible trees")

    policy = (root / "xr-policy.txt").read_text().splitlines()
    shadows = "NOVR_TREE_COSTS=shadows" in policy
    order = (["full", "noShadows", "omit", "noShadows", "full", "omit", "full"]
             if shadows else ["full", "omit", "full", "omit", "full"])
    lines = (root / "tree-costs.txt").read_text().splitlines()
    if len(lines) != len(order):
        raise ValueError("Incomplete sweep series")
    gpu = defaultdict(list)
    for mode, line in zip(order, lines):
        match = re.fullmatch(
            r"(?:mode=(\w+)|omit=(True|False)) calls=(\d+) yawSpan=([\d.]+) (\d+) frames, "
            r".*GPU ([\d.]+)ms\(n=(\d+)\)", line)
        if not match:
            raise ValueError(f"Invalid sweep or missing GPU samples: {line}")
        name, omitted, calls, yaw, frames, ms, n = match.groups()
        if name is None:
            name = "omit" if omitted == "True" else "full"
        if (name != mode or float(yaw) < 78 or int(calls) != len(samples)*int(frames)
                or int(n) < .9*int(frames)):
            raise ValueError(f"Coverage mismatch: {line}")
        gpu[mode].append(float(ms))
    for mode, times in gpu.items():
        print(f"{mode} GPU mean {mean(times):.2f} ms, range {min(times):.2f}–{max(times):.2f}")
    print(f"Total omission delta {mean(gpu['full']) - mean(gpu['omit']):.2f} ms")
    if shadows:
        print(f"Shadow casting delta {mean(gpu['full']) - mean(gpu['noShadows']):.2f} ms")
        print(f"Remaining draw delta {mean(gpu['noShadows']) - mean(gpu['omit']):.2f} ms")


if __name__ == "__main__":
    report(Path(sys.argv[1]))
