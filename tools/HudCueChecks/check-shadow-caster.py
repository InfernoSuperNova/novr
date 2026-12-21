"""Compare the two XR views with a known caster, with and without the near draw."""
from pathlib import Path
import re
import sys

import numpy as np
from PIL import Image


def delta(a, b):
    return np.max(np.abs(a - b), axis=2) > 5


def check(root):
    if (root / "exit-code.txt").read_text().strip() != "0":
        raise ValueError("Caster run failed")
    log = (root / "caster.txt").read_text()
    print(log, end="")
    if "pass=-1" in log or "sun=None" in log:
        raise ValueError("Missing caster shader or light shadows")
    empty = re.findall(r"^(?:present|omitted|restored) empty=(\d+) visible=True", log, re.M)
    if len(empty) != 3:
        raise ValueError("Missing visible caster")
    for eye in (0, 1):
        def read(mode):
            path, = root.glob(f"{mode}-eye{eye}-*.png")
            with Image.open(path) as image:
                return np.asarray(image.convert("RGB"), dtype=np.int16)

        absent, present, omitted, restored = map(read, ("absent", "present", "omitted", "restored"))
        stable = delta(absent, present) & delta(absent, restored) & ~delta(present, restored)
        erased = (stable & ~delta(absent, omitted)).sum()
        print(f"Eye {eye} stable changes {stable.sum()}, reverted to caster-free value {erased}")
        if erased < 1000:
            raise ValueError("Insufficient visible near-shadow change to establish the control")
    if all(int(n) == 12 for n in empty):
        print("False empty reproduced in both eyes. Reject status-based shadow skipping.")
    else:
        print("Status varied. Inspect individual frames before drawing conclusions.")


if __name__ == "__main__":
    check(Path(sys.argv[1]))
