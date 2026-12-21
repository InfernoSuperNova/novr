"""Check the recorded world passes before attributing GPU cost to SSAO inputs."""
from pathlib import Path
import re
from statistics import mean
import sys


def report(root):
    if (root / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Player test failed")
    expected = {
        "full": ["DepthNormalOnlyPass", "Blit SSAO"],
        "normals": ["DepthNormalOnlyPass"],
        "depth": ["Draw Depth Only"],
        "free": ["Copy Depth"],
    }
    tracked = {p for names in expected.values() for p in names}
    for mode, names in expected.items():
        views = []
        world = False
        for line in (root / f"ambient-{mode}.txt").read_text().splitlines():
            if line.startswith("Camera "):
                world = line.startswith("Camera NOVR Main Camera ")
                if world:
                    views.append([])
            name = line.split(" |")[0]
            if world and name in tracked:
                views[-1].append(name)
        if views != [names, names]:
            raise ValueError(f"Unexpected world inputs for {mode}: {views}")

    order = ["full", "normals", "depth", "free", "full", "free", "depth", "normals", "full"]
    data = {mode: [] for mode in expected}
    lines = [s for s in (root / "ambient-costs.txt").read_text().splitlines() if not s.startswith("#")]
    if len(lines) != len(order):
        raise ValueError("Incomplete sweep sequence")
    for mode, line in zip(order, lines):
        m = re.fullmatch(r"mode=(\w+) yawSpan=([\d.]+) (\d+) frames, .* GPU ([\d.]+)ms\(n=(\d+)\)", line)
        if not m or m[1] != mode or float(m[2]) < 78 or int(m[5]) < .9*int(m[3]):
            raise ValueError(f"Invalid sweep or insufficient GPU samples: {line}")
        data[mode].append(float(m[4]))
    for mode, times in data.items():
        print(f"{mode} GPU mean {mean(times):.3f} ms, range {min(times):.2f}–{max(times):.2f}")
    for a, b in (("full", "normals"), ("normals", "depth"), ("depth", "free"), ("full", "free")):
        print(f"{a} to {b} GPU reduction {mean(data[a])-mean(data[b]):.3f} ms")


if __name__ == "__main__":
    report(Path(sys.argv[1]))
