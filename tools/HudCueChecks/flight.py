"""Inspect a NOVR flight or export full-rate poses for benchmark playback."""
import argparse
import csv
import json
import math
from pathlib import Path
import struct
import sys

# BinaryWriter little-endian. Time in seconds, positions in metres, Unity XYZW.
RECORD = struct.Struct("<idd30f")
RECORD_V2 = struct.Struct("<idd32f")
INITIAL_LOAD = struct.Struct("<fi")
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


def read_header(stream):
    version = read_string(stream)
    if version not in ("NOVRflight1", "NOVRflight2"):
        raise ValueError("Unknown flight format")
    game, plane, mission, terrain = (read_string(stream) for _ in range(4))
    header = dict(version=version, game=game, plane=plane, mission=mission, terrain=terrain)
    if version == "NOVRflight2":
        data = stream.read(INITIAL_LOAD.size)
        if len(data) != INITIAL_LOAD.size:
            raise ValueError("Incomplete initial load")
        fuel, count = INITIAL_LOAD.unpack(data)
        if not math.isfinite(fuel) or not -1 <= count <= 65536:
            raise ValueError("Invalid initial load")
        header["initial_fuel_fraction"] = fuel
        header["mounts"] = None if count == -1 else [read_string(stream) or None for _ in range(count)]
    return header


def samples(stream, version="NOVRflight1"):
    record = {"NOVRflight1": RECORD, "NOVRflight2": RECORD_V2}[version]
    last = None
    while data := stream.read(record.size):
        if len(data) < record.size:
            print("Ignoring incomplete final sample", file=sys.stderr)
            break
        row = record.unpack(data)
        if not all(map(math.isfinite, row)):
            raise ValueError(f"Non-finite sample at frame {row[0]}")
        if last and (row[0] <= last[0] or row[1] < last[1] or row[2] < last[2]):
            raise ValueError(f"Out-of-order sample at frame {row[0]}")
        last = row
        yield row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("flight", type=Path)
    export = parser.add_mutually_exclusive_group()
    export.add_argument("--csv", action="store_true", help="write poses and available telemetry to stdout")
    export.add_argument("--metadata", action="store_true", help="write JSON flight header including initial load if recorded")
    args = parser.parse_args()
    with args.flight.open("rb") as stream:
        header = read_header(stream)
        if args.metadata:
            print(json.dumps(header, ensure_ascii=False))
            return
        print("{game} | {plane} | {mission} | {terrain}".format(**header), file=sys.stderr)
        telemetry = header["version"] == "NOVRflight2"
        if telemetry:
            print("Initial fuel {initial_fuel_fraction:.1%} | mounts {mounts}".format(**header), file=sys.stderr)
        if args.csv:
            writer = csv.writer(sys.stdout)
            writer.writerow(COLUMNS + (["fuel_fraction", "throttle"] if telemetry else []))
        count = gaps = 0
        longest = 0
        last = None
        for row in samples(stream, header["version"]):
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
