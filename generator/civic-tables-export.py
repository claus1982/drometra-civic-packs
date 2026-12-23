#!/usr/bin/env python3
"""Joins the delimited tables of a relational address register into the one table the generic reader takes (ADR-0070).

Such a register (Austria's) keeps streets, towns and addresses in separate files of one ZIP. The country descriptor's
"prepare" block names those entries and holds the SELECT that joins them; this script loads them as text into a SQLite
database on disk, next to the output and removed afterwards, and writes the query's columns. Standard library only.

  python scripts/civic-tables-export.py <register.zip> --descriptor tools/civic-packs/sources/at.json --out at.csv
"""
import argparse, csv, io, json, os, sqlite3, sys, tempfile, zipfile


def quoted(name):
    return '"' + name.replace('"', '""') + '"'


def load(db, archive, table, entry, delimiter):
    with archive.open(entry) as binary:
        rows = csv.reader(io.TextIOWrapper(binary, encoding="utf-8-sig", newline=""), delimiter=delimiter)
        header = next(rows)
        db.execute(f"create table {quoted(table)} ({', '.join(quoted(name) + ' text' for name in header)})")
        db.executemany(f"insert into {quoted(table)} values ({', '.join('?' * len(header))})", rows)


def export(register, prepare, out):
    delimiter = prepare.get("delimiter", ";")
    with tempfile.TemporaryDirectory(dir=os.path.dirname(os.path.abspath(out))) as work:
        db = sqlite3.connect(os.path.join(work, "tables.db"))
        with zipfile.ZipFile(register) as archive:
            for table, entry in prepare["tables"].items():
                load(db, archive, table, entry, delimiter)
        cursor = db.execute(prepare["sql"])
        written = 0
        with open(out, "w", encoding="utf-8", newline="") as handle:
            writer = csv.writer(handle, delimiter=";", lineterminator="\n")
            writer.writerow([column[0] for column in cursor.description])
            for row in cursor:
                writer.writerow(row)
                written += 1
        db.close()
    return written


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("register")
    parser.add_argument("--descriptor", required=True)
    parser.add_argument("--out", required=True)
    args = parser.parse_args()
    with open(args.descriptor, encoding="utf-8") as handle:
        rule = json.load(handle)["format"]["prepare"]
    print(f"{export(args.register, rule, args.out)} rows written", file=sys.stderr)
