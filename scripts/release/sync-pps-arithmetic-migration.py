#!/usr/bin/env python3
"""Keep stdin-compatible cumulative SQL installers in sync with the canonical migration."""
import argparse
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--check", action="store_true")
args = parser.parse_args()
root = Path(__file__).resolve().parents[2]
scripts = root / "src/Miningcore/Persistence/Postgres/Scripts"
marker = "-- BEGIN GENERATED PPS ARITHMETIC MIGRATION"
legacy = "-- Stop all share producers/relays and drain recovery journals before upgrading."
canonical = (scripts / "add_pps_arithmetic_version.sql").read_text().replace("\\set ON_ERROR_STOP on\n", "")
for name in ("createdb.sql", "add_share_accounting.sql"):
    path = scripts / name
    original = path.read_text()
    prefix = original.split(marker)[0].split(legacy)[0].rstrip()
    body = canonical
    if name == "createdb.sql":
        # Fresh install is already in one caller-owned transaction.
        body = body.replace("\nBEGIN;\n", "\n", 1).removesuffix("COMMIT;\n")
        body += "SELECT pg_catalog.set_config('role',current_setting('miningcore.install_role'),true),\n    pg_catalog.set_config('search_path',current_setting('miningcore.install_path'),true);\n"
    expected = prefix + "\n\n" + marker + "\n-- Source: add_pps_arithmetic_version.sql; run scripts/release/sync-pps-arithmetic-migration.py\n" + body
    if args.check:
        if original != expected:
            raise SystemExit(f"{name}: generated arithmetic migration is stale")
    else:
        path.write_text(expected, newline="\n")
