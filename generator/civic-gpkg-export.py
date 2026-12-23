#!/usr/bin/env python3
"""Exports the addresses of a GeoPackage to the delimited table the generic reader takes (ADR-0070).

A GeoPackage is a SQLite file the .NET generator deliberately does not read. The country descriptor's "prepare" block
holds the SELECT that flattens the register's tables and names the geometry column; this script runs it read-only and
writes the query's own columns plus `x` and `y`, in the source's coordinate system: a point as it is, any other
geometry as the middle of its envelope. Standard library only.

  python scripts/civic-gpkg-export.py <file.gpkg> --descriptor tools/civic-packs/sources/nl.json --out nl.csv
"""
import argparse, csv, json, pathlib, sqlite3, struct, sys

_ENVELOPE = {0: 0, 1: 32, 2: 48, 3: 48, 4: 64}


def centre(blob):
    """(x, y) of a GeoPackage geometry blob; None for an empty one, or a non-point without an envelope."""
    if blob is None or len(blob) < 8 or blob[:2] != b"GP":
        return None
    flags = blob[3]
    envelope = _ENVELOPE.get((flags >> 1) & 7)
    if flags & 0x10 or envelope is None:  # empty geometry, or a header this format does not have
        return None
    order = "<" if flags & 1 else ">"
    if envelope:
        west, east, south, north = struct.unpack(order + "dddd", blob[8:40])
        return (west + east) / 2, (south + north) / 2
    wkb = blob[8:]
    order = "<" if wkb[0] == 1 else ">"
    if struct.unpack(order + "I", wkb[1:5])[0] % 1000 != 1:
        return None
    return struct.unpack(order + "dd", wkb[5:21])


def export(gpkg, sql, geometry, out):
    db = sqlite3.connect(pathlib.Path(gpkg).resolve().as_uri() + "?mode=ro", uri=True)
    cursor = db.execute(sql)
    names = [column[0] for column in cursor.description]
    if geometry not in names:
        raise SystemExit(f"the query returns no column named {geometry}")
    at = names.index(geometry)
    writer = csv.writer(out, delimiter=";", lineterminator="\n")
    writer.writerow(names[:at] + names[at + 1:] + ["x", "y"])
    written = without_point = 0
    for row in cursor:
        point = centre(row[at])
        if point is None:
            without_point += 1
        writer.writerow(list(row[:at] + row[at + 1:]) + ([f"{point[0]:.3f}", f"{point[1]:.3f}"] if point else ["", ""]))
        written += 1
    db.close()
    return written, without_point


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("gpkg")
    parser.add_argument("--descriptor", required=True)
    parser.add_argument("--out", required=True)
    args = parser.parse_args()
    with open(args.descriptor, encoding="utf-8") as handle:
        prepare = json.load(handle)["format"]["prepare"]
    with open(args.out, "w", encoding="utf-8", newline="") as handle:
        written, without_point = export(args.gpkg, prepare["sql"], prepare["geometryColumn"], handle)
    print(f"{written} rows written, {without_point} without a point", file=sys.stderr)
