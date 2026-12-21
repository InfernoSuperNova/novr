"""Compare conditional GPU frame-time changes from one frozen breakdown run."""
import argparse
from pathlib import Path
import re
from statistics import mean


def series(root, file, tests, calls):
    rows = (root / file).read_text().splitlines()
    if len(rows) != len(tests):
        raise ValueError(f"Incomplete {file}: expected {len(tests)} rows, got {len(rows)}")
    by_name = {}
    for row, label in zip(rows, tests):
        match = re.search(r"calls=([0-9/]+) (?:sort=\d+/\d+ )?(.+?): (\d+) frames, .*GPU ([0-9.]+)ms\(n=(\d+)\)", row)
        if not match or match[2] != label:
            raise ValueError(f"Expected {label} in {file}: {row}")
        n = int(match[3])
        if n < 2 or int(match[5]) < n - 2 or float(match[4]) <= 0:
            raise ValueError(f"Missing GPU samples: {row}")
        if list(map(int, match[1].split("/"))) != [2*n]*calls:
            raise ValueError(f"Expected one call per eye per stage: {row}")
        if file == "raster.txt":
            count = 8 if label == "both 1px" else 4 if label.endswith("1px") else 0
            if not row.startswith(f"scissored={count*n} "):
                raise ValueError(f"Unexpected scissor count: {row}")
        by_name.setdefault(label, []).append(float(match[4]))
    refs = by_name["reference"]
    print(f"{file} controls {min(refs):.2f} to {max(refs):.2f} ms")
    return by_name


def checked_repeat(root, repeat):
    """Only replace a whole survey, including both reference windows."""
    if repeat is None:
        return root
    if (repeat / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Repeat failed")
    def settings(path):
        hashes = [line.split()[0] for line in (path / "input-sha256.txt").read_text().splitlines()]
        result = (path / "result.txt").read_text()
        setup = re.split(r", [0-9.]+s, ", result)[0]
        scene = result.split("hour ")[1]
        # Sub-millimetre tracking variation and frame counts differ on repeat.
        setup = re.sub(r"separation (0[.]0[0-9]{2})[0-9]m", r"separation \1m", setup)
        scene = re.sub(r"clear air [0-9]+/[0-9]+", "clear air", scene)
        scene = re.sub(r"(frames|stacks|views) [0-9]+", r"\1", scene)
        return hashes, (path / "xr-policy.txt").read_bytes(), setup, scene
    if settings(root) != settings(repeat):
        raise ValueError("Different build, XR policy, hardware, view or scene in repeat")
    print(f"Using complete repeated survey from {repeat}")
    return repeat


def report(root, clouds=None, late=None):
    if (root / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Unity benchmark failed")
    ref = "reference"
    w, c, both, omit = "world 1px", "cockpit 1px", "both 1px", "omit both"
    r = series(root, "raster.txt", [ref,w,c,both,omit,ref,omit,both,c,w,ref], 4)
    composite = "without composite"
    ray = composite + " + raymarch"
    volume = ray + " + volume"
    v = series(checked_repeat(root, clouds), "cloud-costs.txt", [ref,composite,ray,volume,ray,composite,ref], 3)
    final = "without final"
    hud = final + " + HUD"
    post = hud + " + post"
    bloom = post + " + bloom"
    p = series(checked_repeat(root, late), "post-stages.txt", [ref,final,hud,post,bloom,post,hud,final,ref], 4)
    optimized = (root / "rebuild.txt").exists()
    if optimized:
        log = (root / "rebuild.txt").read_text().splitlines()
        counts, = [re.fullmatch(r"recorded=(\d+) dispatched=(\d+) failure=", line)
                   for line in log if line.startswith("recorded=")]
        if not counts or not int(counts[1]) or counts[1] != counts[2]:
            raise ValueError("Cloud reconstruction counts inconsistent")
        print("Optimized cloud trial", *[line for line in log if line.startswith(("shared=", "direct=", "recorded="))])
    print("Control means (ms):", *(f"{name} {mean(table[ref]):.3f}" for name, table in
                                  (("raster", r), ("cloud", v), ("late", p))))
    print("GPU milliseconds saved by omission. Conditional changes overlap.")
    print("Forward and reverse compare each sweep with its adjacent control.")
    print("Single center windows are shared between sweeps.")
    print(f"{'Change (ms)':46} {'Mean':>7} {'Forward':>8} {'Reverse':>8}")
    for name, data, before, after in [
        ("World + cockpit color draws", r, ref, omit),
        ("  Scissor world alone", r, ref, w),
        ("  Scissor cockpit alone", r, ref, c),
        ("  Scissor both to 1 pixel", r, ref, both),
        ("  Omit remaining draws", r, both, omit),
        ("Cloud stages", v, ref, volume),
        ("  Composite", v, ref, composite),
        ("  Raymarch + reconstruction" if optimized else "  Raymarch", v, composite, ray),
        ("  Cloud depth", v, ray, volume),
        ("Final blit + HUD after bloom + post + bloom", p, ref, bloom),
        ("  Final blit", p, ref, final),
        ("  HUD after bloom", p, final, hud),
        ("  Uber post", p, hud, post),
        ("  Bloom", p, post, bloom),
    ]:
        a, b = data[before], data[after]
        print(f"{name:46} {mean(a)-mean(b):7.2f} {a[0]-b[0]:8.2f} {a[-1]-b[-1]:8.2f}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("results", type=Path)
    parser.add_argument("--cloud-repeat", type=Path)
    parser.add_argument("--post-repeat", type=Path)
    args = parser.parse_args()
    report(args.results, args.cloud_repeat, args.post_repeat)
