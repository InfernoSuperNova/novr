"""Inspect a NOVR flight or export full-rate poses for benchmark playback."""
import argparse
import csv
import math
from pathlib import Path
import struct
import sys

# BinaryWriter little-endian. Time in seconds, positions in metres, Unity XYZW.
RECORD = struct.Struct("<idd30f")
POSES = ("aircraft_global", "cockpit_global", "head_calibrated", "camera_in_cockpit")
COLUMNS = ["frame", "elapsed", "simulation", "zoom", "radar_altitude"] + [
    f"{pose}_{axis}" for pose in POSES for axis in ("x", "y", "z", "qx", "qy", "qz", "qw")
]


def read_string(stream):
    size = 0
    for shift in range(0, 35, 7):
        b = stream.read(1)
        if not b:
            raise ValueError("Incomplete flight header")
        size |= (b[0] & 127) << shift
        if b[0] < 128:
            if size > 65536:
                break
            data = stream.read(size)
            if len(data) != size:
                raise ValueError("Truncated flight metadata")
            return data.decode("utf-8")
    raise ValueError("Invalid string length")


def samples(stream):
    last = None
    while data := stream.read(RECORD.size):
        if len(data) < RECORD.size:
            print("Ignoring incomplete final sample", file=sys.stderr)
            break
        row = RECORD.unpack(data)
        if not all(map(math.isfinite, row)):
            raise ValueError(f"Non-finite sample at frame {row[0]}")
        if last and (row[0] <= last[0] or row[1] < last[1] or row[2] < last[2]):
            raise ValueError(f"Out-of-order sample at frame {row[0]}")
        last = row
        yield row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("flight", type=Path)
    parser.add_argument("--csv", action="store_true", help="write poses to stdout")
    args = parser.parse_args()
    with args.flight.open("rb") as stream:
        if read_string(stream) != "NOVRflight1":
            raise ValueError("Unknown flight format")
        game, plane, mission, terrain = (read_string(stream) for _ in range(4))
        print(f"{game} | {plane} | {mission} | {terrain}", file=sys.stderr)
        if args.csv:
            writer = csv.writer(sys.stdout)
            writer.writerow(COLUMNS)
        count = gaps = 0
        longest = 0
        last = None
        for row in samples(stream):
            if last:
                delta = row[1] - last[1]
                longest = max(longest, delta)
                gaps += delta > .25
            if args.csv:
                writer.writerow(row)
            last = row
            count += 1
        if not last:
            raise ValueError("No completed samples")
        print(f"{count} frames, {last[1]:.2f}s elapsed, {last[2]:.2f}s simulation, "
              f"{gaps} gaps over 250ms, longest interval {longest:.3f}s", file=sys.stderr)


if __name__ == "__main__":
    main()
