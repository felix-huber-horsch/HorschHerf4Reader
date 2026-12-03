"""Reader for HYDAC HMG 4000 measurement files (*.herf4), e.g. Querverteilung_*.herf4.

The file is not encrypted. Layout (reverse-engineered, little-endian):
  * binary header, then a UTF-16LE info text ("=== Allgemeines === ... === Messkanäle ===")
  * per-channel descriptor blocks (letter, name, range max as float64, unit)
  * one data block per channel: marker 6c 21 37 ce, N x float32 samples, 4 zero bytes

Usage:
  python read_herf4.py FILE.herf4 [more files...]   -> writes FILE.csv next to each file
  python read_herf4.py FILE.herf4 --print            -> prints metadata + summary stats
  python read_herf4.py *.herf4  /  python read_herf4.py SOME_FOLDER  /  python read_herf4.py
                                                     -> wildcards and folders work (also in PowerShell);
                                                        no argument = all .herf4 in current folder

From Python:
  from read_herf4 import read_herf4
  meta, channels = read_herf4("file.herf4")   # channels: {name: [floats]}
"""
import csv
import re
import struct
import sys
from datetime import datetime
from pathlib import Path

MARKER = bytes.fromhex("6c2137ce")


def _info_text(data: bytes) -> str:
    m = re.search(rb"(?:[\x09\x0a\x0d\x20-\x7e\xa0-\xff]\x00){20,}", data)
    if not m:
        raise ValueError("no info text found - not an herf4 file?")
    return m.group().decode("utf-16le")


def _parse_info(text: str) -> dict:
    meta = {"info_text": text, "channels": []}
    if m := re.search(r"(\d+) Millisekunden Messrate", text):
        meta["rate_ms"] = int(m.group(1))
    if m := re.search(r"(\d+) Kan.le, (\d+) Datens.tze", text):
        meta["n_channels"], meta["n_samples"] = int(m.group(1)), int(m.group(2))
    if m := re.search(r"Gestartet am (\S+)\s+(\S+)", text):
        meta["start"] = datetime.strptime(f"{m.group(1)} {m.group(2)}", "%d.%m.%y %H:%M:%S")
    if m := re.search(r"Aufgenommen mit (.+)", text):
        meta["device"] = m.group(1).strip()
    # "  * A: MP_01_ID_13 0,00 bis 25,00 bar"
    for m in re.finditer(r"\*\s+(\w+): (.+?) (-?[\d,]+) bis (-?[\d,]+) ?(.*)", text):
        letter, name, lo, hi, unit = m.groups()
        meta["channels"].append({
            "letter": letter, "name": name.strip(), "unit": unit.strip(),
            "min": float(lo.replace(",", ".")), "max": float(hi.replace(",", ".")),
        })
    return meta


def read_herf4(path):
    data = Path(path).read_bytes()
    meta = _parse_info(_info_text(data))
    nch, n = meta["n_channels"], meta["n_samples"]
    block = 4 + 4 * n + 4

    # find a chain of nch consecutive data blocks
    start = data.find(MARKER)
    while start >= 0:
        if all(data[start + k * block: start + k * block + 4] == MARKER for k in range(nch)) \
                and start + nch * block <= len(data):
            break
        start = data.find(MARKER, start + 1)
    else:
        raise ValueError("data blocks not found")

    channels = {}
    for k, ch in enumerate(meta["channels"][:nch]):
        off = start + k * block + 4
        values = struct.unpack_from(f"<{n}f", data, off)
        channels[ch["name"]] = [round(v, 6) for v in values]
    return meta, channels


def to_csv(path, out=None):
    meta, channels = read_herf4(path)
    out = Path(out or Path(path).with_suffix(".csv"))
    rate = meta.get("rate_ms", 1) / 1000
    units = {c["name"]: c["unit"] for c in meta["channels"]}
    names = list(channels)
    with out.open("w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["time_s"] + [f"{nm} [{units[nm]}]" if units.get(nm) else nm for nm in names])
        for i in range(meta["n_samples"]):
            w.writerow([round(i * rate, 6)] + [channels[nm][i] for nm in names])
    return out


def to_dataframe(path):
    """Requires pandas. Returns (meta, DataFrame indexed by time in seconds)."""
    import pandas as pd
    meta, channels = read_herf4(path)
    df = pd.DataFrame(channels)
    df.index = df.index * meta.get("rate_ms", 1) / 1000
    df.index.name = "time_s"
    return meta, df


if __name__ == "__main__":
    import glob
    args = [a for a in sys.argv[1:] if not a.startswith("--")] or ["."]
    files = []
    for a in args:  # PowerShell/cmd don't expand wildcards, so do it here; folders = all *.herf4 inside
        if Path(a).is_dir():
            files += sorted(str(f) for f in Path(a).glob("*.herf4"))
        else:
            files += sorted(glob.glob(a)) or [a]
    if not files:
        sys.exit("no .herf4 files found\n" + __doc__)
    for p in files:
        if "--print" in sys.argv:
            meta, chans = read_herf4(p)
            print(f"{p}: start {meta.get('start')}, {meta['n_samples']} samples @ {meta.get('rate_ms')} ms")
            for c in meta["channels"]:
                v = chans[c["name"]]
                print(f"  {c['letter']:>3} {c['name']:<22} min {min(v):8.3f}  mean {sum(v)/len(v):8.3f}"
                      f"  max {max(v):8.3f} {c['unit']}")
        else:
            print("wrote", to_csv(p))
