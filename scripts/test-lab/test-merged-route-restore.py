"""Verify a v1 upgrade and OID-changing logical restore, only in with-postgres.sh."""
import os
from pathlib import Path
import subprocess
import tempfile
from uuid import uuid4


def main():
    cs = dict(part.split("=", 1) for part in os.environ["MININGCORE_TEST_POSTGRES"].split(";") if part)
    if cs["Host"] != "127.0.0.1" or cs["Database"] != "miningcore_tests":
        raise RuntimeError("requires the disposable local PostgreSQL lab")
    env = dict(os.environ, PGHOST=cs["Host"], PGPORT=cs["Port"], PGUSER=cs["Username"], PGPASSWORD=cs["Password"])
    binaries = Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"])

    def run(program, *args):
        return subprocess.check_output([binaries / program, *args], env=env, text=True).strip()

    def sql(database, command):
        return run("psql", "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", database, "-c", command)

    def check(value, expected):
        if value != expected:
            raise RuntimeError(f"expected {expected!r}, observed {value!r}")

    path = Path(sql(cs["Database"], "SHOW data_directory"))
    if path.name != "data" or path.parent.parent != Path("/tmp") or not path.parent.name.startswith("miningcore-lab-postgres."):
        raise RuntimeError("not a with-postgres.sh data directory")
    root = Path(__file__).resolve().parents[2]
    source, restored = ("route_" + uuid4().hex for _ in range(2))
    for db in (source, restored):
        run("createdb", db)
    sql(source, "CREATE TABLE shares(miner text, work int); INSERT INTO shares VALUES ('quarter',25),('finder',75);"
        "CREATE TABLE blocks(id bigint,poolid text,blockheight int,status text,type text);"
        "INSERT INTO blocks VALUES(1,'doge',1,'pending','auxpow')")
    run("psql", "-Xq", "-v", "ON_ERROR_STOP=1", "-d", source, "-f", root / "scripts/test-lab/fixtures/merged-route-control-v1.sql")
    schema = "miningcore_route_control."
    sql(source, f"INSERT INTO {schema}routes VALUES ('shares'::regclass,'ltc','doge',1,true,'SOLO','PROP')")
    report = run("psql", "-XAtq", "-d", source, "-f", root / "scripts/ops/upgrade-merged-route-control-v2.sql")
    check(report.splitlines()[-1], "doge|1|1|pending")
    def admit(db, n, scheme):
        return sql(db, f"SELECT {schema}settlement_v1('shares'::regclass,'blocks'::regclass,{n},'doge','{scheme}')")
    check(admit(source, 1, "PROP"), "f")  # old unbound round is not silently adopted
    sql(source, "INSERT INTO blocks VALUES(2,'doge',2,'pending','auxpow')")
    check(admit(source, 2, "PROP"), "t")
    with tempfile.TemporaryDirectory() as tmp:
        archive = Path(tmp) / "routes.dump"
        run("pg_dump", "-Fc", "-f", archive, source)
        run("pg_restore", "--exit-on-error", "-d", restored, archive)
    if sql(source, "SELECT 'shares'::regclass::oid") == sql(restored, "SELECT 'shares'::regclass::oid"):
        raise RuntimeError("restore failed to exercise changed OIDs")
    for scheme in ("SOLO", "PROP"):
        check(admit(restored, 2, scheme), "f")
    # DBA reconciliation in this proven one-route fixture; never auto-adopt a copy.
    sql(restored, f"""BEGIN;
        UPDATE {schema}routes SET shares_root='shares'::regclass;
        UPDATE {schema}rounds SET blocks_root='blocks'::regclass,policy.shares_root='shares'::regclass;
        UPDATE {schema}binding_v2 SET shares_root='shares'::regclass,blocks_root='blocks'::regclass;
        COMMIT""")
    check(admit(restored, 2, "SOLO"), "f")
    check(admit(restored, 2, "PROP"), "t")
    check(admit(restored, 1, "PROP"), "f")
    sql(restored, "ALTER TABLE blocks DISABLE TRIGGER miningcore_capture_merged_round")
    check(admit(restored, 2, "PROP"), "f")
    print("Merged route v1 upgrade, pending-round hold, logical restore and capture-trigger checks passed")


if __name__ == "__main__":
    main()
