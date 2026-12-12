"""Build the offline catalog from a local AutoEq checkout. Usage: python _tools/build_headphone_catalog.py <AutoEq>"""
import bisect
import csv
import json
import math
import sys
from pathlib import Path

# https://github.com/jaakkopasanen/AutoEq/tree/7ae0f56d53074872b028649617a22bbb4232feb7
TARGETS = {
    "in-ear": ["Harman in-ear 2019", "Harman in-ear 2017-2", "oratory1990 in-ear", "AutoEq in-ear",
               "Harman in-ear 2017-1", "Harman in-ear 2016", "Harman in-ear 2019 without bass",
               "Harman in-ear 2017-2 without bass", "Harman in-ear 2017-1 without bass",
               "Harman in-ear 2016 without bass", "oratory1990 in-ear without bass"],
    "over-ear": ["Harman over-ear 2018", "Harman over-ear 2015", "oratory1990 optimum hifi over-ear",
                 "Harman over-ear 2013", "Harman over-ear 2018 without bass", "Harman over-ear 2015 without bass",
                 "Harman over-ear 2013 without bass", "Diffuse field GRAS KEMAR"],
    "5128 in-ear": ["JM-1 with Harman filters", "JM-1 with Harman treble filter",
                    "Diffuse field 5128 -1dB per octave", "Diffuse field 5128"],
    "5128 over-ear": ["LMG 5128 0.6", "LMG 5128 0.6 without bass"],
}
for provider in ("Rtings", "Innerfidelity", "Headphone.com Legacy"):
    TARGETS[provider + " in-ear"] = [provider + " " + name for name in
                                     ("Harman in-ear 2019", "AutoEq in-ear", "Harman in-ear 2019 without bass")]
    TARGETS[provider + " over-ear"] = [provider + " " + name for name in
                                       ("Harman over-ear 2018", "Harman over-ear 2018 without bass")]

SOURCES = ["oratory1990", "Super Review", "Kuulokenurkka", "HypetheSonics", "ToneDeafMonk", "Jaytiss",
           "Hi End Portable", "RikudouGoku", "Harpo", "Fahryst", "Regan Cipher", "Kazi", "Filk", "DHRME",
           "kr0mka", "Auriculares Argentina", "freeryder05", "Bakkwatan", "Ted's Squig Hoard",
           "Rtings", "Innerfidelity", "Headphone.com Legacy"]


def measurements(paths, compatible):
    rigs = {}
    for target in compatible:
        group = {"Harman in-ear 2019": "in-ear", "Harman over-ear 2018": "over-ear",
                 "HMS II.3 Harman in-ear 2019": "HMS in-ear", "HMS II.3 Harman over-ear 2018": "HMS over-ear",
                 "JM-1 with Harman filters": "5128 in-ear", "LMG 5128 0.6 without bass": "5128 over-ear"}.get(target["label"])
        if group:
            for rig in target["compatible"]:
                source = rig["source"]
                if source not in SOURCES:
                    continue
                subfolder = rig.get("rig", "HMS II.3" if source == "Rtings" else "")
                folder = f"{source}/data/{rig['form']}/{subfolder}".rstrip("/")
                rigs[folder.casefold()] = (source, rig["form"], group)
    entries = []
    for path in paths:
        rig = rigs.get(path.parent.as_posix().casefold())
        if rig:
            source, form, group = rig
            entries.append((SOURCES.index(source), path.as_posix(), source, form, group, path))
    seen = set()
    for _, _, source, form, group, path in sorted(entries):
        key = " ".join(path.stem.casefold().split())
        if key not in seen:
            seen.add(key)
            if group.startswith("HMS "):
                group = source + group[3:]
            yield source, form, group, path


FREQUENCIES = [20, 22.4, 25, 28, 31.5, 35.5, 40, 45, 50, 56, 63, 71, 80, 90, 100, 112, 125, 140, 160, 180,
               200, 224, 250, 280, 315, 355, 400, 450, 500, 560, 630, 710, 800, 900, 1000, 1120, 1250, 1400,
               1600, 1800, 2000, 2240, 2500, 2800, 3150, 3550, 4000, 4500, 5000, 5600, 6300, 7100, 8000,
               9000, 10000, 11200, 12500, 14000, 16000, 18000, 20000]


def response(path):
    with path.open(encoding="utf-8-sig") as stream:
        reader = csv.reader(stream)
        if [col.strip() for col in next(reader)] not in (["frequency", "raw"], ["* Freq(Hz)", "SPL(dB)"]):
            raise ValueError(f"Unexpected response columns in {path}")
        samples = [(float(hz), float(db)) for hz, db in reader]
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
    root = source / "measurements"
    compatible = json.loads((source / "webapp/data/targets.json").read_text(encoding="utf-8"))
    paths = (path.relative_to(root) for path in root.glob("*/data/**/*.csv"))
    rows = [["type", "group", "name", "source", "form", *map(str, FREQUENCIES)]]
    for group, names in TARGETS.items():
        for name in names:
            rows.append(["target", group, name, "AutoEq", group.split()[-1], *response(source / "targets" / (name + ".csv"))])
    used = set()
    for provider, form, group, path in measurements(paths, compatible):
        rows.append(["measurement", group, path.stem, provider, form, *response(root / path)])
        used.add(provider)
    if used != set(SOURCES):
        raise ValueError(f"Missing measurements from {set(SOURCES) - used}")
    output = Path(__file__).resolve().parents[1] / "Libraries" / "AutoEq" / "Headphones.tsv"
    output.write_text("".join("\t".join(row) + "\n" for row in rows), encoding="utf-8", newline="\r\n")


if __name__ == "__main__":
    build(Path(sys.argv[1]))
