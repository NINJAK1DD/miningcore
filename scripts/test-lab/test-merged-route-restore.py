"""Verify v1/v2 upgrades and an OID-changing logical restore, only in with-postgres.sh."""
import os
import re
import json
from pathlib import Path
import subprocess
import sys
import tempfile
from uuid import uuid4

from relay_resolution import verify_relay_resolution


def main():
    cs = dict(part.split("=", 1) for part in os.environ["MININGCORE_TEST_POSTGRES"].split(";") if part)
    if cs["Host"] != "127.0.0.1" or cs["Database"] != "miningcore_tests":
        raise RuntimeError("requires the disposable local PostgreSQL lab")
    env = dict(os.environ, PGHOST=cs["Host"], PGPORT=cs["Port"], PGUSER=cs["Username"], PGPASSWORD=cs["Password"])
    binaries = Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"])
    container = os.environ.get("MININGCORE_ROUTE_TEST_SERVICE")
    root = Path(__file__).resolve().parents[2]
    token = uuid4().hex
    scratch = "/tmp/route_" + token
    if container:
        if os.environ.get("GITHUB_ACTIONS") != "true" or not re.fullmatch("[0-9a-f]{64}", container):
            raise RuntimeError("expected an exact Actions PostgreSQL service ID")
        ports = subprocess.check_output(["docker", "port", container, "5432/tcp"], text=True).splitlines()
        if not any(p in ("127.0.0.1:"+cs["Port"], "0.0.0.0:"+cs["Port"]) for p in ports):
            raise RuntimeError("service does not match the host test port")
        subprocess.run(["docker", "exec", container, "mkdir", "-m", "700", scratch], check=True)
        for folder in ("scripts/ops", "scripts/test-lab/fixtures", "src/Miningcore/Persistence/Postgres/Scripts"):
            subprocess.run(["docker", "cp", str(root / folder), container+":"+scratch+"/"], check=True)

    def run(program, *args, stderr=None):
        if container:
            args = [scratch+"/"+a.parent.name+"/"+a.name if isinstance(a,Path) and a.is_relative_to(root) else a for a in args]
            command = ["docker","exec","-e","PGUSER","-e","PGPASSWORD","-e","PGHOST","-e","PGOPTIONS",container,program]
        else:
            command = [binaries / program]
        return subprocess.check_output([*command, *args], env=env, text=True, stderr=stderr).strip()

    def sql(database, command):
        return run("psql", "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", database, "-c", command)

    def check(value, expected):
        if value != expected:
            raise RuntimeError(f"expected {expected!r}, observed {value!r}")

    path = Path(sql(cs["Database"], "SHOW data_directory"))
    if not container and (path.name != "data" or path.parent.parent != Path("/tmp") or not path.parent.name.startswith("miningcore-lab-postgres.")):
        raise RuntimeError("not a with-postgres.sh data directory")
    source, restored = ("route_" + uuid4().hex for _ in range(2))
    for db in (source, restored):
        run("createdb", db)
    runtime = "route_user_"+token
    group = "route_group_"+token
    sql(source, f"CREATE ROLE {runtime} LOGIN; CREATE ROLE {group}; GRANT {group} TO {runtime}")
    env["PGOPTIONS"]="-c miningcore.route_runtime_roles="+json.dumps([runtime])
    verify_relay_resolution(root, runtime, run, sql, check, container, scratch)
    run("psql","-Xq","-1","-v","ON_ERROR_STOP=1","-d",source,"-f",root/"src/Miningcore/Persistence/Postgres/Scripts/createdb.sql")
    sql(source, """CREATE SCHEMA side; CREATE TABLE side.shares (LIKE shares); CREATE TABLE side.blocks (LIKE blocks);
        INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,type,created,transactionconfirmationdata)
        VALUES('legacy',1,1,'pending','auxpow',now(),'legacy')""")
    def rejected(operation):
        try:
            operation()
        except subprocess.CalledProcessError:
            return
        raise RuntimeError("unsafe provisioning unexpectedly succeeded")
    installer=root/"scripts/ops/create-merged-route-control.sql"
    upgrade=root/"scripts/ops/upgrade-merged-route-control-v2.sql"
    def apply(path, *, db=source, stderr=None):
        return run("psql","-XAtq","-v","ON_ERROR_STOP=1","-d",db,"-f",path,stderr=stderr)

    def require_role_list(path, db=source):
        # A previous psql session is not sufficient. Check the intended
        # refusal, not just an error from a missing file or a bad grant.
        options = env.pop("PGOPTIONS")
        try:
            apply(path, db=db, stderr=subprocess.PIPE)
        except subprocess.CalledProcessError as exc:
            if exc.returncode != 3 or "Set miningcore.route_runtime_roles" not in exc.stderr:
                print(exc.stderr, file=sys.stderr)
                raise
        else:
            raise RuntimeError(f"{path.name} accepted a missing runtime login list")
        finally:
            env["PGOPTIONS"] = options

    schema = "miningcore_route_control."
    # Keep the runtime probe limited to the exact operator grant list.
    grants = """GRANT USAGE ON SCHEMA miningcore_route_control TO miningcore;
GRANT EXECUTE ON FUNCTION miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text),
  miningcore_route_control.ready_v2(oid,oid),
  miningcore_route_control.captured_v3(oid,oid,bigint,text,boolean),
  miningcore_route_control.pps_retention_v2(oid,oid,text),
  miningcore_route_control.uncommissioned_v1(oid,text,text),
  miningcore_route_control.settlement_v1(oid,oid,bigint,text,text),
  miningcore_route_control.historical_v1(oid,text,text) TO miningcore;"""
    guide = (root / "docs/merged-mining-litecoin-dogecoin.md").read_text(encoding="utf-8")
    check(guide.count(grants), 1)

    def grant_and_check(db):
        sql(db, grants.replace("TO miningcore;", f"TO {runtime};"))
        check(sql(db, f"""SET SESSION AUTHORIZATION {runtime};
            SELECT {schema}ready_v2('shares'::regclass,'blocks'::regclass)
               AND NOT has_function_privilege('{schema}capture_round()', 'EXECUTE')
               AND NOT has_table_privilege('{schema}routes', 'UPDATE')"""), "t")

    def admit(db, n, scheme, pool="doge"):
        return sql(db, f"""SET SESSION AUTHORIZATION {runtime};
            SELECT {schema}settlement_v1('shares'::regclass,'blocks'::regclass,{n},'{pool}','{scheme}')""")

    # A verified v2 installation already has captured terms and historical receipts.
    v2 = "route_" + uuid4().hex
    run("createdb", v2)
    run("psql", "-Xq", "-1", "-v", "ON_ERROR_STOP=1", "-d", v2, "-f",
        root / "src/Miningcore/Persistence/Postgres/Scripts/createdb.sql")
    apply(root / "scripts/test-lab/fixtures/merged-route-control-v2.sql", db=v2)

    def snapshot():
        return [sql(v2, f"SELECT * FROM {schema}{table}") for table in ("routes", "rounds", "historical_receipts")]

    def trigger():
        return sql(v2, """SELECT tgenabled, pg_get_triggerdef(oid) FROM pg_trigger
            WHERE tgrelid='blocks'::regclass AND tgname='miningcore_capture_merged_round'""")

    before, original_trigger = snapshot(), trigger()
    check(all(before) and original_trigger.startswith("O|"), True)
    require_role_list(upgrade, v2)
    check(snapshot(), before)
    check(trigger(), original_trigger)
    check(sql(v2, f"SELECT to_regprocedure('{schema}registered_v3(oid,oid)') IS NULL"), "t")
    apply(upgrade, db=v2)
    check(snapshot(), before)
    check(trigger(), original_trigger)
    grant_and_check(v2)
    check(sql(v2, f"""SET SESSION AUTHORIZATION {runtime};
        SELECT revision FROM {schema}historical_v1('shares'::regclass,'old-sender',repeat('a',64))"""), "1")
    check(admit(v2, 1, "PROP"), "t")
    check(admit(v2, 1, "SOLO"), "f")

    require_role_list(installer)
    check(sql(source,"SELECT to_regnamespace('miningcore_route_control') IS NULL"),"t")
    sql(source,f"ALTER DEFAULT PRIVILEGES GRANT UPDATE ON TABLES TO {runtime}")
    rejected(lambda: apply(installer))
    check(sql(source,"SELECT to_regnamespace('miningcore_route_control') IS NULL"),"t")
    sql(source,f"ALTER DEFAULT PRIVILEGES REVOKE UPDATE ON TABLES FROM {runtime}")
    # The login must not be able to assume the installer even without a direct table grant.
    check(sql(source,"SELECT current_user"),"miningcore")
    sql(source,f"GRANT miningcore TO {runtime}")
    rejected(lambda: apply(installer))
    check(sql(source,"SELECT to_regnamespace('miningcore_route_control') IS NULL"),"t")
    sql(source,f"REVOKE miningcore FROM {runtime}")
    run("psql", "-Xq", "-v", "ON_ERROR_STOP=1", "-d", source, "-f", root / "scripts/test-lab/fixtures/merged-route-control-v1.sql")
    sql(source, f"INSERT INTO {schema}routes VALUES ('shares'::regclass,'ltc','doge',1,true,'SOLO','PROP'),"
        f"('shares'::regclass,'old','legacy',1,true,'SOLO','PROP'); GRANT UPDATE(revision) ON {schema}routes TO {group}")
    rejected(lambda: apply(upgrade))
    sql(source,f"REVOKE UPDATE(revision) ON {schema}routes FROM {group}")
    routes = f"SELECT * FROM {schema}routes ORDER BY parent"
    original_routes = sql(source, routes)
    require_role_list(upgrade)
    check(sql(source, routes), original_routes)
    check(sql(source, f"SELECT to_regclass('{schema}rounds') IS NULL"), "t")
    report=apply(upgrade)
    check(sql(source, routes), original_routes)
    check(report.splitlines()[-1], "legacy|1|1|pending")
    grant_and_check(source)
    check(admit(source, 1, "PROP", "legacy"), "f")
    proof=str(uuid4())
    sql(source, f"""BEGIN; INSERT INTO share_accounting_groups VALUES('{proof}',2,repeat('A',64),now());
        INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
          VALUES('doge','quarter','',2,1,1,now()-interval '1 second');
        INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
          VALUES('doge','finder','',2,3,1,now(),'{proof}',3,5000000000);
        INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,type,miner,reward,hash,created,transactionconfirmationdata,winningaccountingid)
          VALUES('doge',2,1,'pending','auxpow','finder',100,repeat('a',64),now(),'round','{proof}'); COMMIT""")
    check(admit(source, 2, "PROP"), "t")
    with tempfile.TemporaryDirectory() as tmp:
        archive = Path(scratch if container else tmp) / "routes.dump"
        run("pg_dump", "-Fc", "-f", archive, source)
        run("pg_restore", "--exit-on-error", "-d", restored, archive)
    if sql(source, "SELECT 'shares'::regclass::oid") == sql(restored, "SELECT 'shares'::regclass::oid"):
        raise RuntimeError("restore failed to exercise changed OIDs")
    for scheme in ("SOLO", "PROP"):
        check(admit(restored, 2, scheme), "f")
    for db in (source,restored):
        check(sql(db,f"SELECT {schema}registered_v3('side.shares'::regclass,'side.blocks'::regclass)"),"f")
        check(sql(db,f"SELECT {schema}registered_v3('shares'::regclass,'blocks'::regclass)"),"t")
    # DBA reconciliation in this proven one-route fixture; never auto-adopt a copy.
    sql(restored, f"""BEGIN;
        UPDATE {schema}routes SET shares_root='shares'::regclass;
        UPDATE {schema}rounds SET blocks_root='blocks'::regclass,policy.shares_root='shares'::regclass;
        UPDATE {schema}binding_v2 SET shares_root='shares'::regclass,blocks_root='blocks'::regclass;
        COMMIT""")
    check(admit(restored, 2, "SOLO"), "f")
    check(admit(restored, 2, "PROP"), "t")
    check(admit(restored, 1, "PROP", "legacy"), "f")
    for firing in ("AFTER UPDATE ON blocks FOR EACH ROW", "AFTER INSERT ON blocks FOR EACH ROW WHEN (NEW.type='merged-parent')"):
        check(sql(restored,f"""BEGIN; DROP TRIGGER miningcore_capture_merged_round ON blocks;
            CREATE TRIGGER miningcore_capture_merged_round {firing} EXECUTE FUNCTION {schema}capture_round();
            SELECT {schema}ready_v2('shares'::regclass,'blocks'::regclass); ROLLBACK"""),"f")
    sql(source,"""INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,created,transactionconfirmationdata)
        SELECT 'bench',i,1,'confirmed',now(),'' FROM generate_series(1,100000)i; ANALYZE blocks""")
    query=f"""SELECT EXISTS(SELECT FROM blocks b LEFT JOIN {schema}rounds r ON r.blocks_root='blocks'::regclass
        AND r.block_id=b.id AND r.pool=b.poolid WHERE b.poolid='bench' AND b.type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
        AND b.status IN ('pending','quarantined') AND b.type IS DISTINCT FROM 'bitcoin-coinbase-direct'
        AND (CASE WHEN (r.policy).parent='bench' THEN (r.policy).parent_scheme ELSE (r.policy).auxiliary_scheme END) IS DISTINCT FROM 'PPS')"""
    for state in ("f","t"):
        if state=="t":
            sql(source,"INSERT INTO blocks(poolid,blockheight,networkdifficulty,type,status,created,transactionconfirmationdata) VALUES('bench',100001,1,'auxpow','pending',now(),'bench')")
        check(sql(source,query),state)
        plan=sql(source,"EXPLAIN (ANALYZE, BUFFERS) "+query)
        print(plan)
        if "idx_blocks_round_unresolved" not in plan:
            raise RuntimeError("retention did not use the bounded unresolved-round index")
    print("Merged upgrade, effective permissions, independent ledger, restore and capture checks passed")
    print(restored)


if __name__ == "__main__":
    main()
