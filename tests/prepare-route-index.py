"""Prepare offline Windows and JVM index fixtures from seven public catalog entries."""

import argparse
import ipaddress
import json
from pathlib import Path


def emit(folder, prefix, rows):
    names = [name for row in rows for name in row["domains"]]
    ranges = [rule for row in rows for rule in row["ips"]]
    if len(names) + len(ranges) != (3918 if prefix else 1426):
        raise ValueError("Unexpected catalog size")
    numeric = []
    for rule in ranges:
        if "-" in rule:
            first, last = map(ipaddress.IPv4Address, rule.split("-"))
        else:
            block = ipaddress.IPv4Network(rule, strict=False)
            first, last = block.network_address, block.broadcast_address
        numeric.append(f"{int(first)} {int(last)}")
    for key, lines in [("patterns", names), ("ranges", ranges), ("numeric", numeric)]:
        (folder / f"{prefix}{key}.txt").write_text("\n".join(lines), encoding="ascii")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path, help="MIGA_BENCH folder containing all.json ordered by ID")
    folder = parser.parse_args().folder
    rows = json.loads((folder / "all.json").read_text(encoding="utf-8-sig"))
    if [(row["id"], row["version"]) for row in rows] != [
        (1, 3), (2, 3), (3, 3), (4, 3), (5, 2), (6, 2), (7, 2)
    ]:
        raise ValueError("Expected catalog IDs 1 through 7 with versions 3,3,3,3,2,2,2")
    emit(folder, "", rows[3:0:-1])
    emit(folder, "all", rows)


if __name__ == "__main__":
    main()
