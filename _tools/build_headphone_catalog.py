"""Build the offline catalog from a local AutoEq checkout. Usage: python _tools/build_headphone_catalog.py <AutoEq>"""
import bisect
import csv
import math
import sys
from pathlib import Path

# https://github.com/jaakkopasanen/AutoEq/tree/7ae0f56d53074872b028649617a22bbb4232feb7
TARGETS = {
    "in-ear": ["Harman in-ear 2019", "Harman in-ear 2017-2", "oratory1990 in-ear"],
    "over-ear": ["Harman over-ear 2018", "Harman over-ear 2015", "oratory1990 optimum hifi over-ear"],
}
FREQUENCIES = [20, 22.4, 25, 28, 31.5, 35.5, 40, 45, 50, 56, 63, 71, 80, 90, 100, 112, 125, 140, 160, 180,
               200, 224, 250, 280, 315, 355, 400, 450, 500, 560, 630, 710, 800, 900, 1000, 1120, 1250, 1400,
               1600, 1800, 2000, 2240, 2500, 2800, 3150, 3550, 4000, 4500, 5000, 5600, 6300, 7100, 8000,
               9000, 10000, 11200, 12500, 14000, 16000, 18000, 20000]


def response(path):
    with path.open(encoding="utf-8-sig") as stream:
        samples = [(float(row["frequency"]), float(row["raw"])) for row in csv.DictReader(stream)]
    frequencies, levels = zip(*samples)
    if not all(math.isfinite(v) for v in levels) or not all(a < b for a, b in zip(frequencies, frequencies[1:])):
        raise ValueError(path)
    # AutoEq supplies an evenly spaced log grid. Average a sixth of an octave around each sample.
    half_band = 2 ** (1 / 12)
    values = []
    for hz in FREQUENCIES:
        start = bisect.bisect_left(frequencies, hz / half_band)
        end = bisect.bisect_right(frequencies, hz * half_band)
        values.append(sum(levels[start:end]) / (end - start))
    reference = values[FREQUENCIES.index(1000)]
    return [f"{value - reference:.2f}" for value in values]


def build(source):
    rows = [["type", "form", "name", *map(str, FREQUENCIES)]]
    for form, targets in TARGETS.items():
        for name in targets:
            rows.append(["target", form, name, *response(source / "targets" / (name + ".csv"))])
        files = sorted((source / "measurements" / "oratory1990" / "data" / form).glob("*.csv"), key=lambda p: p.name)
        if not files:
            raise FileNotFoundError(form)
        for path in files:
            rows.append(["measurement", form, path.stem, *response(path)])
    output = Path(__file__).resolve().parents[1] / "Libraries" / "AutoEq" / "Headphones.tsv"
    output.write_text("".join("\t".join(row) + "\n" for row in rows), encoding="utf-8", newline="\r\n")


if __name__ == "__main__":
    build(Path(sys.argv[1]))
