"""Run only under with-postgres.sh, against its newly initialized private cluster."""
import os
from pathlib import Path
import re
import secrets
import subprocess
import textwrap

repo = Path(__file__).resolve().parents[2]
bin_dir = Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"])
match = re.fullmatch(r"Host=127\.0\.0\.1;Port=(\d+);Username=miningcore;Password=([0-9a-f]{64});Database=miningcore_tests",
                     os.environ["MININGCORE_TEST_POSTGRES"])
if not match:
    raise SystemExit("Use with-postgres.sh; refusing an external database")
env = {k: v for k, v in os.environ.items() if not k.startswith("PG")}
env.update(PGHOST="127.0.0.1", PGPORT=match[1], PGUSER="miningcore", PGPASSWORD=match[2],
           PGDATABASE="miningcore_tests", FIXTURE_PASSWORD=secrets.token_hex(32))
preflight = "scripts/ops/check-public-schema-create.sql"


def client(program):
    command = [str(bin_dir / program)]
    cid = os.environ.get("MININGCORE_TEST_POSTGRES_CONTAINER")
    if cid:
        if not re.fullmatch("[0-9a-f]{64}", cid):
            raise ValueError("Expected a disposable container ID")
        # Pass secret values only via environment, never in the command line.
        options = [arg for key in ("PGHOST", "PGPORT", "PGUSER", "PGPASSWORD", "PGDATABASE", "FIXTURE_PASSWORD")
                   for arg in ("-e", key)]
        command = ["docker", "exec", "-i", *options, cid, *command]
    return command


def sql(query, *, user=None, role=None, error=None, db=None, atomic=False,
        expected="miningcore_tests", include=None):
    args = ["-XqAtw", "-v", "ON_ERROR_STOP=1"]
    args += ["-v", "preflight=" + str(include or repo / preflight)]
    args += ["-v", "operator_sql_dir=" + str(include or repo / "scripts/ops"),
             "-v", "runtime_role=app_runtime"]
    if expected is not None:
        args += ["-v", "expected_database=" + expected]
    if role is not None:
        args += ["-v", "restricted_role=" + role]
    if atomic:
        args += ["-1"]
    session = env.copy()
    if db:
        session["PGDATABASE"] = db
    if user:
        session.update(PGUSER=user, PGPASSWORD=env["FIXTURE_PASSWORD"])
    result = subprocess.run(client("psql") + args + ["-f", "-"], input=query, text=True, cwd=repo,
                            env=session, capture_output=True, timeout=30)
    diagnostic = result.stderr.replace(env["FIXTURE_PASSWORD"], "[redacted]").replace(env["PGPASSWORD"], "[redacted]")
    if error:
        if result.returncode != 3 or error not in result.stderr:
            raise RuntimeError(f"Expected psql refusal: {error}; exit {result.returncode}: {diagnostic}")
    elif result.returncode:
        raise RuntimeError(diagnostic)
    return result.stdout.strip()


def equal(actual, expected):
    if actual != expected:
        raise RuntimeError(f"Expected {expected!r}, got {actual!r}")


# A mismatch is a stop signal, not proof of isolation on its own. with-postgres.sh
# creates the native scratch directory; the matrix launcher creates a new private
# container and passes its ID to client(). Never point the driver at a shared cluster.
if not re.fullmatch(r"/tmp/miningcore-lab-postgres\.[A-Za-z0-9]+/data", sql("SHOW data_directory;")):
    raise SystemExit("Not a fresh with-postgres.sh cluster")
print("Disposable PostgreSQL", sql("SHOW server_version;"))
server_version_num = sql("SHOW server_version_num;")
sql(r"""\getenv pw FIXTURE_PASSWORD
CREATE ROLE app_runtime LOGIN PASSWORD :'pw';
CREATE ROLE recovery_user NOLOGIN NOINHERIT PASSWORD :'pw';
CREATE ROLE wallet_operator NOLOGIN NOINHERIT PASSWORD :'pw';
CREATE ROLE creator_group;
CREATE ROLE "Quoted ' operator";
CREATE DATABASE legacy_source;
""")


def check(role, error=None, db=None):
    return sql("SET TRANSACTION READ ONLY;\n\\i :preflight", role=role, atomic=True, error=error, db=db,
               expected=db or "miningcore_tests")


for role in ["recovery_user", "wallet_operator", "Quoted ' operator"]:
    equal(check(role), f"Restricted role public-schema CREATE check passed: database miningcore_tests role {role} "
          f"server_version_num {server_version_num}")
check("absent", "Restricted role not found")
check("", "Restricted role not found")
check(None, "Missing restricted_role")
sql(r"\i :preflight", role="wallet_operator", expected=None, error="Missing expected_database")
sql(r"\i :preflight", role="wallet_operator", db="legacy_source", error="Unexpected database")
financial = "SET TRANSACTION READ ONLY;\n" + r"\i scripts/ops/check-financial-login.sql"
sql(financial, atomic=True, error="Missing restricted_role")
sql(financial, role="wallet_operator", expected=None, atomic=True, error="Missing expected_database")
for missing in ("", "absent", "WALLET_OPERATOR"):
    sql(financial, role=missing, atomic=True, error="Dedicated login not found")
sql(financial, role="wallet_operator", db="legacy_source", atomic=True, error="Unexpected database")
sql("ALTER DATABASE legacy_source OWNER TO wallet_operator;")
check("wallet_operator", "ownership", db="legacy_source")
# Emulate an upgraded database where public is owned independently of the database.
sql("ALTER SCHEMA public OWNER TO miningcore; REVOKE CREATE ON SCHEMA public FROM PUBLIC;", db="legacy_source")
equal(sql("SELECT has_schema_privilege('wallet_operator','public','CREATE');", db="legacy_source"), "f")
check("wallet_operator", "database ownership", db="legacy_source")
sql(financial, role="wallet_operator", db="legacy_source", expected="legacy_source", atomic=True, error="cluster-shared")
# A database is a shared object even when acceptance runs in a different database.
sql(financial, role="wallet_operator", atomic=True, error="cluster-shared")
sql("ALTER DATABASE legacy_source OWNER TO creator_group; GRANT creator_group TO wallet_operator;")
check("wallet_operator", "database ownership", db="legacy_source")
sql("REVOKE creator_group FROM wallet_operator;")
sql("ALTER DATABASE legacy_source OWNER TO miningcore;")
check("wallet_operator", db="legacy_source")
sql(financial, role="wallet_operator", db="legacy_source", expected="legacy_source", atomic=True)
sql("ALTER SCHEMA public OWNER TO pg_database_owner;", db="legacy_source")
sql("GRANT CREATE ON SCHEMA public TO PUBLIC;", db="legacy_source")
dump = subprocess.run(client("pg_dump") + ["--schema-only", "-d", "legacy_source"],
                      capture_output=True, text=True, check=True, env=env, timeout=30).stdout
sql(dump)
for role in ["recovery_user", "wallet_operator"]:
    check(role, "PUBLIC has CREATE")
# Even previously issued grants and LOGIN in the same batch must roll back.
sql("GRANT creator_group TO wallet_operator;\nALTER ROLE wallet_operator LOGIN;\n\\i " + preflight,
    role="wallet_operator", atomic=True, error="PUBLIC has CREATE")
equal(sql("SELECT rolcanlogin OR pg_has_role(oid,'creator_group','MEMBER') FROM pg_roles WHERE rolname='wallet_operator';"), "f")

sql("""GRANT CREATE ON SCHEMA public TO app_runtime, creator_group;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT CREATE ON SCHEMA public TO recovery_user;
GRANT creator_group TO wallet_operator;""")
check("recovery_user", "effective CREATE")
check("wallet_operator", "can assume")
sql("ALTER ROLE recovery_user INHERIT; REVOKE CREATE ON SCHEMA public FROM recovery_user; GRANT creator_group TO recovery_user;")
check("recovery_user", "effective CREATE")
sql("REVOKE creator_group FROM recovery_user, wallet_operator; ALTER ROLE recovery_user NOINHERIT;")
if int(server_version_num) >= 160000:
    sql("GRANT creator_group TO wallet_operator WITH INHERIT FALSE, SET FALSE;")
    check("wallet_operator")  # Membership alone does not confer either path on 16+.
    sql("REVOKE creator_group FROM wallet_operator;")
    sql("GRANT creator_group TO wallet_operator WITH ADMIN TRUE, INHERIT FALSE, SET FALSE;")
    check("wallet_operator", "administrative authority")
    sql("REVOKE creator_group FROM wallet_operator;")
    sql("CREATE ROLE admin_bridge; GRANT creator_group TO admin_bridge WITH ADMIN TRUE, INHERIT FALSE, SET FALSE; "
        "GRANT admin_bridge TO wallet_operator WITH SET TRUE, INHERIT FALSE;")
    check("wallet_operator", "administrative authority")
    sql("REVOKE admin_bridge FROM wallet_operator; REVOKE creator_group FROM admin_bridge;")
    sql("GRANT creator_group TO admin_bridge WITH SET FALSE, INHERIT TRUE; "
        "GRANT admin_bridge TO wallet_operator WITH SET TRUE, INHERIT FALSE;")
    check("wallet_operator", "can assume")
    sql("REVOKE admin_bridge FROM wallet_operator; REVOKE creator_group FROM admin_bridge;")
sql("CREATE ROLE intermediate; GRANT creator_group TO intermediate; GRANT intermediate TO wallet_operator;")
check("wallet_operator", "can assume")
sql("REVOKE creator_group FROM intermediate; ALTER ROLE intermediate CREATEROLE;")
check("wallet_operator", "administrative authority")
sql("REVOKE intermediate FROM wallet_operator; ALTER ROLE intermediate NOCREATEROLE;")
for flag in ("SUPERUSER", "CREATEROLE", "CREATEDB", "REPLICATION", "BYPASSRLS"):
    sql("ALTER ROLE wallet_operator " + flag + ";")
    check("wallet_operator", "administrative authority: " + flag)
    sql("ALTER ROLE wallet_operator NO" + flag + ";")
# ACL preflight is not an object-inventory or custom-schema certificate.
sql("CREATE TABLE public.legacy_evidence(id integer); ALTER TABLE public.legacy_evidence OWNER TO wallet_operator; "
    "CREATE SCHEMA custom_fixture AUTHORIZATION wallet_operator;", db="legacy_source")
sql("REVOKE CREATE ON SCHEMA public FROM PUBLIC;", db="legacy_source")
check("wallet_operator", db="legacy_source")
equal(sql("SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid='public.legacy_evidence'::regclass;",
          db="legacy_source"), "wallet_operator")
sql("DROP TABLE public.legacy_evidence;", db="legacy_source")
sql("ALTER SCHEMA public OWNER TO recovery_user; REVOKE CREATE ON SCHEMA public FROM recovery_user;", db="legacy_source")
sql("REVOKE CREATE ON SCHEMA public FROM PUBLIC;", db="legacy_source")
check("recovery_user", "ownership", db="legacy_source")
sql("DROP SCHEMA public;", db="legacy_source")
check("wallet_operator", "Schema public not found", db="legacy_source")

# Use the shipped migrations and the two documented provisioning recipes.
migrations = "src/Miningcore/Persistence/Postgres/Scripts/"
sql("""CREATE TABLE public.payout_manager_ownership(id smallint PRIMARY KEY);
CREATE TABLE public.payment_batches(poolid text, transactionconfirmationdata text, created timestamptz);
ALTER TABLE public.payout_manager_ownership OWNER TO app_runtime;
ALTER TABLE public.payment_batches OWNER TO app_runtime;
""" + "\\i " + migrations + "add_payout_recovery_audit.sql\n" +
    "SET miningcore.wallet_control_app_role='app_runtime';\n\\i " + migrations + "add_wallet_payout_control.sql")

doc = (repo / "docs/database.md").read_text()


def recovery_block(name):
    block = doc.split(f"<!-- BEGIN DEDICATED RECOVERY {name} -->")[1].split("```sql\n")[1]
    return re.sub(r"\bminingcore\b", "app_runtime", block.split("```")[0].replace(
        "miningcore_recovery", "recovery_user").replace("DATABASE miningcore ", "DATABASE miningcore_tests "))


recovery = recovery_block("GRANTS") + "\nALTER ROLE recovery_user LOGIN;\n" + recovery_block("CHECK")
doc_wallet = (repo / "docs/emergency-wallet-stop.md").read_text().split(r"\set restricted_role wallet_stop_operator")[1]
wallet = "\\set restricted_role wallet_stop_operator\n" + textwrap.dedent(doc_wallet.split("```")[0]).strip()
wallet = wallet.replace("wallet_stop_operator", "wallet_operator")


def catalog_state():
    # Fresh administrator session; compare ACLs (including functions), owners,
    # LOGIN flags and memberships, not merely the expected error string.
    options = ", inherit_option, set_option" if int(server_version_num) >= 160000 else ""
    return sql(f"""SELECT oid, rolcanlogin, rolinherit FROM pg_roles ORDER BY oid;
        SELECT roleid, member, grantor, admin_option{options} FROM pg_auth_members ORDER BY roleid, member, grantor;
        SELECT oid, nspowner, nspacl FROM pg_namespace ORDER BY oid;
        SELECT oid, relowner, relacl FROM pg_class ORDER BY oid;
        SELECT attrelid, attnum, attacl FROM pg_attribute WHERE attacl IS NOT NULL ORDER BY 1,2;
        SELECT oid, proowner, proacl FROM pg_proc ORDER BY oid;
        SELECT oid, datdba, datacl FROM pg_database ORDER BY oid;""")


sql("REVOKE CONNECT ON DATABASE miningcore_tests FROM PUBLIC; GRANT CONNECT ON DATABASE miningcore_tests TO app_runtime;")
for batch, role in [(wallet, "wallet_operator"), (recovery, "recovery_user")]:
    sql(f"ALTER ROLE {role} INHERIT;")
    before = catalog_state()
    sql(batch, error="SAVEPOINT can only be used in transaction blocks")
    equal(catalog_state(), before)
    sql("GRANT CREATE ON SCHEMA public TO PUBLIC;")
    before = catalog_state()
    sql(batch, atomic=True, error="PUBLIC has CREATE")
    equal(catalog_state(), before)
    sql("REVOKE CREATE ON SCHEMA public FROM PUBLIC;")
    before = catalog_state()
    sql(batch, atomic=True, include=repo / "absent-preflight.sql", error="absent-preflight.sql")
    equal(catalog_state(), before)
    # Run the unmodified recipe against a preflight-only bundle. Echo sent SQL
    # so an early include failure cannot pass for a rollback after enabling LOGIN.
    partial = repo / "scripts/test-lab/fixtures/preflight-only"
    missing = partial / "check-financial-login.sql"
    if missing.exists():
        raise RuntimeError(f"Expected incomplete fixture, found {missing}")
    trace = sql("\\set ECHO queries\n" + batch, atomic=True, include=partial,
                error=str(missing))
    if "Restricted role public-schema CREATE check passed:" not in trace or f"ALTER ROLE {role} LOGIN;" not in trace:
        raise RuntimeError("Missing-file test did not reach LOGIN after the successful preflight")
    equal(catalog_state(), before)
    # Harmless membership does not give CREATE; the real final standalone-role
    # acceptance must reject it AFTER all grants and LOGIN were issued.
    sql(f"GRANT intermediate TO {role};")
    before = catalog_state()
    sql(batch, atomic=True, error="incoming or outgoing")
    equal(catalog_state(), before)
    sql(f"REVOKE intermediate FROM {role};")
    sql(f"GRANT {role} TO intermediate;")
    before = catalog_state()
    sql(batch, atomic=True, error="incoming or outgoing")
    equal(catalog_state(), before)
    sql(f"REVOKE {role} FROM intermediate;")
    sql(f"CREATE TABLE public.legacy_owned(i int); ALTER TABLE public.legacy_owned OWNER TO {role};")
    before = catalog_state()
    sql(batch, atomic=True, error="owns objects")
    equal(catalog_state(), before)
    sql("DROP TABLE public.legacy_owned;")


def reject_grant(batch, resource, grantee, *, privilege="EXECUTE", delegation=True):
    option = " WITH GRANT OPTION" if delegation else ""
    sql(f"GRANT {privilege} ON {resource} TO {grantee}{option};")
    before = catalog_state()
    refusal = "wallet permission check failed" if batch == wallet else "recovery permission check failed"
    sql(batch, atomic=True, error="WITH GRANT OPTION" if delegation else refusal)
    equal(catalog_state(), before)
    sql(f"REVOKE {privilege} ON {resource} FROM {grantee};")


control = "miningcore_payout_control."
pause = control + "set_paused(boolean,bigint,text)"
reconcile = control + "reconcile_batch(uuid,bigint,text)"
audit = sql("SELECT 'miningcore_audit_' || 'public.payout_manager_ownership'::regclass::oid;")
append = audit + ".record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)"
if int(server_version_num) >= 170000:
    reject_grant(wallet, "TABLE " + control + "state", "wallet_operator", privilege="MAINTAIN", delegation=False)
    for relation in ("public.payout_manager_ownership", "public.payment_batches", audit + ".payout_manager_recovery_events"):
        reject_grant(recovery, "TABLE " + relation, "recovery_user", privilege="MAINTAIN", delegation=False)
for func in (pause, reconcile):
    reject_grant(wallet, "FUNCTION " + func, "wallet_operator")
    for grantee in ("PUBLIC", "app_runtime"):
        reject_grant(wallet, "FUNCTION " + func, grantee, delegation=False)
reject_grant(recovery, "FUNCTION " + append, "recovery_user")
reject_grant(recovery, "SCHEMA public", "recovery_user", privilege="USAGE")
reject_grant(wallet, "TABLE " + control + "state", "wallet_operator", privilege="SELECT")
reject_grant(recovery, "TABLE public.payment_batches", "recovery_user", privilege="SELECT(poolid)")
sql("CREATE VIEW miningcore_payout_control.test_view AS SELECT id FROM miningcore_payout_control.state; "
    "CREATE SEQUENCE miningcore_payout_control.test_seq;")
reject_grant(wallet, "TABLE " + control + "test_view", "wallet_operator", privilege="UPDATE", delegation=False)
reject_grant(wallet, "SEQUENCE " + control + "test_seq", "wallet_operator", privilege="USAGE", delegation=False)
sql("GRANT UPDATE(revision) ON miningcore_payout_control.state TO wallet_operator;")
before = catalog_state()
sql(wallet, atomic=True, error="Dedicated wallet permission check failed")
equal(catalog_state(), before)
sql("REVOKE UPDATE(revision) ON miningcore_payout_control.state FROM wallet_operator;")
sql(recovery, atomic=True)
sql(wallet, atomic=True)
# A legacy LOGIN INHERIT needs no credential rotation or separate ALTER.
for batch, role in [(recovery, "recovery_user"), (wallet, "wallet_operator")]:
    sql(f"ALTER ROLE {role} INHERIT;")
    if role == "recovery_user":
        sql(recovery_block("CHECK"), atomic=True, error="must be NOINHERIT")
    sql(batch.replace(f"ALTER ROLE {role} LOGIN;", ""), atomic=True)
    equal(sql("SELECT rolcanlogin AND NOT rolinherit FROM pg_roles WHERE rolname=current_user;", user=role), "t")
standalone = sql("SET TRANSACTION READ ONLY; SET LOCAL search_path = public;\n" + recovery_block("CHECK")
                 + "\nSHOW search_path; SHOW transaction_read_only;", atomic=True)
equal(standalone.splitlines()[-2:], ["pg_catalog, pg_temp", "on"])

for role in ["recovery_user", "wallet_operator"]:
    before = catalog_state()
    for _ in range(2):
        check(role)
    equal(catalog_state(), before)
    equal(sql("SELECT session_user, has_schema_privilege(current_user,'public','CREATE');", user=role), role + "|f")
    sql("CREATE TABLE public.denied(i int);", user=role, error="permission denied for schema")
sql(f"""BEGIN;
SELECT pg_advisory_xact_lock(19779,5259609);
SELECT * FROM {audit}.record_payout_recovery(gen_random_uuid(),gen_random_uuid(),1,'lab',1,now(),now(),'lab',2,'lab check');
ROLLBACK;""", user="recovery_user")
equal(sql("BEGIN; SELECT miningcore_payout_control.set_paused(true,1,'lab check'); ROLLBACK;", user="wallet_operator"), "2")
token = "00000000-0000-4000-8000-000000000001"
sql(f"INSERT INTO {control}batches(batch_id,owner_id,generation,pool_id,payout_digest) "
    f"VALUES('{token}', gen_random_uuid(),1,'lab',repeat('0',64));")
equal(sql(f"BEGIN; SELECT pg_advisory_xact_lock(19779,5259609); "
          f"SELECT {control}reconcile_batch('{token}',1,'lab check'); COMMIT;", user="wallet_operator"), "2")
equal(sql(f"SELECT resolution FROM {control}batches WHERE batch_id='{token}';"), "reconciled")
for call in ("set_paused(true,2,'lab')", f"reconcile_batch('{token}',2,'lab')"):
    sql("SELECT " + control + call + ";", user="app_runtime", error="permission denied")
for call in (f"begin_batch('{token}','{token}',1,'lab',repeat('0',64))", f"finish_batch('{token}','{token}',1)"):
    sql("SELECT " + control + call + ";", user="wallet_operator", error="permission denied")
for table in ("state", "events"):
    sql("DELETE FROM " + control + table + " WHERE false;", user="wallet_operator", error="permission denied")
sql("SET ROLE wallet_operator;", user="app_runtime", error="permission denied")
sql("CREATE TABLE public.app_probe(i int); INSERT INTO public.app_probe VALUES (1);", user="app_runtime")
equal(sql("SELECT i FROM public.app_probe;", user="app_runtime"), "1")
print("PASS: atomic legacy upgrades, isolated non-delegating logins, rollback, and restricted wallet/recovery operations")
