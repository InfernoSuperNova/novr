import io
import struct
import unittest

from flight import read_header, samples


def string(value):
    data = value.encode()
    assert len(data) < 128
    return bytes([len(data)]) + data


def header(version, extra=b""):
    return b"".join(map(string, [version, "0.35", "Multirole1", "Free Flight", "Inland"])) + extra


class FlightFormat(unittest.TestCase):
    def test_v1_poses(self):
        frame = struct.pack("<idd30f", 17, 1, 2, *range(30))
        stream = io.BytesIO(header("NOVRflight1") + frame)
        info = read_header(stream)
        self.assertNotIn("mounts", info)
        self.assertEqual(list(samples(stream, info["version"])), [(17, 1, 2, *range(30))])

    def test_v2_ordered_slots_and_changing_telemetry(self):
        load = struct.pack("<fi", .25, 3) + string("A") + string("") + string("B")
        stream = io.BytesIO(header("NOVRflight2", load) +
                            struct.pack("<idd32f", 17, 1, 2, *range(30), .25, .5) +
                            struct.pack("<idd32f", 18, 2, 3, *range(30), .125, 1))
        info = read_header(stream)
        self.assertEqual(info["mounts"], ["A", None, "B"])
        self.assertEqual(info["initial_fuel_fraction"], .25)
        rows = list(samples(stream, info["version"]))
        self.assertEqual([r[-2:] for r in rows], [(.25, .5), (.125, 1)])
        self.assertEqual(rows[1][3:33], tuple(range(30)))

    def test_missing_and_empty_are_distinct(self):
        for count, expected in [(-1, None), (0, [])]:
            data = header("NOVRflight2", struct.pack("<fi", .5, count))
            self.assertEqual(read_header(io.BytesIO(data))["mounts"], expected)

    def test_incomplete_load(self):
        for extra in (b"", struct.pack("<fi", .5, 1), struct.pack("<fi", .5, -2)):
            with self.assertRaises(ValueError):
                read_header(io.BytesIO(header("NOVRflight2", extra)))


if __name__ == "__main__":
    unittest.main()
