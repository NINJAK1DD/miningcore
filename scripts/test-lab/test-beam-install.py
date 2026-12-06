#!/usr/bin/env python3
"""Run with scripts/test-lab/with-postgres.sh on a private disposable cluster."""
import json
import os
from pathlib import Path
import subprocess
import uuid

root = Path(__file__).resolve().parents[2]
sql = root / "src/Miningcore/Persistence/Postgres/Scripts"
archive = root / "scripts/ops/archive-beam-legacy-decision.sql"
settings = dict(item.split("=", 1) for item in os.environ["MININGCORE_TEST_POSTGRES"].split(";"))
if (settings["Host"], settings["Database"]) != ("127.0.0.1", "miningcore_tests"):
    raise SystemExit("Requires the disposable loopback test lab")
env = dict(os.environ, PGHOST=settings["Host"], PGPORT=settings["Port"], PGUSER=settings["Username"],
           PGPASSWORD=settings["Password"])


def psql(db, statement=None, args=(), failure=None):
    p = subprocess.run(["psql", "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", db, *args],
                       env=env, input=statement, text=True, capture_output=True)
    if (failure is None and p.returncode) or (failure is not None and
                                               (not p.returncode or failure not in p.stderr)):
        raise RuntimeError(f"Unexpected psql result: {p.returncode}: {p.stderr}")
    return p.stdout.strip()


base = settings["Database"]
if not psql(base, "SHOW data_directory").startswith("/tmp/miningcore-lab-postgres."):
    raise SystemExit("Refusing a non-lab cluster")
suffix = uuid.uuid4().hex
fresh, legacy, role = (p + suffix for p in ("fresh_", "legacy_", "ledger_"))
psql(base, f"CREATE ROLE {role}; CREATE DATABASE {fresh}; CREATE DATABASE {legacy} OWNER {role};")
try:
    # Use unchanged packaged SQL and file-input arguments. The pre-existing
    # sentinel blocks table causes a failure *after* the Beam control DDL.
    install = ("--single-transaction", "-f", str(sql / "createdb.sql"))
    psql(fresh, "CREATE TABLE blocks(sentinel integer)")
    psql(fresh, args=install, failure='relation "blocks" already exists')
    if psql(fresh, "SELECT to_regclass('shares') IS NULL AND to_regnamespace('miningcore_beam_control') IS NULL") != "t":
        raise RuntimeError("Partial fresh installation survived rollback")
    psql(fresh, "DROP TABLE blocks")
    psql(fresh, args=install)
    if psql(fresh, "SELECT to_regclass('pps_arithmetic_transitions') IS NOT NULL") != "t":
        raise RuntimeError("Fresh retry did not complete")

    psql(legacy, f"SET ROLE {role}; CREATE TABLE shares(poolid text,blockheight bigint,miner text,"
         "created timestamptz,source text,networkdifficulty float8);")
    migration = f"SET ROLE {role};\n\\i {sql / 'add_beam_receipts.sql'}\n"
    psql(legacy, migration)
    psql(legacy, f"SET ROLE {role}; ALTER TABLE beam_proof_claims ADD resolution smallint, ADD resolutionaudit jsonb; "
         "INSERT INTO beam_proof_claims(poolid,proofkey,claimkey,outcomes,resolution,resolutionaudit) "
         "SELECT 'test',n||':'||repeat('A',64),repeat('B',64),3,n,jsonb_build_object('prior',n) FROM generate_series(1,2) n")
    psql(legacy, migration, failure="independently reconcile")
    for n, verdict in enumerate(("accepted", "rejected"), 1):
        record = json.dumps([n, {"prior": n}])
        psql(legacy, f"""BEGIN;
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='test';
SET LOCAL beam_case.proof='{n}:{'A' * 64}';
SET LOCAL beam_case.claim='{'B' * 64}';
SET LOCAL beam_case.case_id='{uuid.uuid4()}';
SET LOCAL beam_case.decision='{verdict}';
SET LOCAL beam_case.evidence_sha256='{'c' * 64}';
SET LOCAL beam_case.legacy_record='{record}';
SET LOCAL beam_case.ledger_review='all origins, balances and wallet batches reconciled';
\\i {archive}
GRANT SELECT ON miningcore_beam_control.legacy_archive TO {role};
COMMIT;""")
        if n == 1:
            psql(legacy, migration, failure="missing or changed")
    psql(legacy, migration)
    psql(legacy, migration)
    if psql(legacy, """SELECT count(*) FROM miningcore_beam_control.decisions d
        JOIN miningcore_beam_control.legacy_archive a USING(ledger,poolid,proofkey,claimkey)
        WHERE d.resolution=a.resolution AND d.resolutionaudit->'legacy'=a.original""") != "2":
        raise RuntimeError("Reviewed historical decisions did not survive replay")
finally:
    psql(base, f"DROP DATABASE {fresh}; DROP DATABASE {legacy}; DROP ROLE {role};")
print("PASS: atomic fresh install, retry, incomplete archive refusal and two adjudicated legacy decisions")
