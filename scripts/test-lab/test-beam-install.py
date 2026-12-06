#!/usr/bin/env python3
"""Run with scripts/test-lab/with-postgres.sh on a private disposable cluster."""
import json
import hashlib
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
    # A rejected ordinary share and a released deferred winner at the SAME
    # height. Only the latter can have rejected deferred weight.
    def digest(data):
        return hashlib.sha256(data).hexdigest().upper()

    def candidate(pool, block_id, byte, deferred, outcomes):
        raw = byte * 112
        physical = "42:" + digest(bytes.fromhex(raw))
        commitment = digest((raw + ":beam-late-credit-v1:2").encode())
        marker = "beam-late-credit-v1:2" if deferred else "beam-accepted-v1:" + commitment
        original = json.dumps(["finder", None, 62135596800000000, 4.0, marker], separators=(",", ":"))
        claim = digest(original.encode())
        stored = "beam-released-v1:" + commitment if deferred else marker
        psql(legacy, f"""SET ROLE {role};
INSERT INTO blocks VALUES({block_id},'{pool}',42,'finder',to_timestamp(0),NULL,4,
    '{'confirmed' if deferred else 'orphaned'}','{stored}','{'a' * 64 if deferred else raw}');
INSERT INTO beam_proof_claims(poolid,proofkey,claimkey,outcomes) VALUES('{pool}','{physical}','{claim}',{outcomes});""")
        return physical, claim, raw, original

    psql(legacy, f"""SET ROLE {role}; CREATE TABLE blocks(id bigint PRIMARY KEY,poolid text,blockheight bigint,
        miner text,created timestamptz,source text,networkdifficulty float8,status text,transactionconfirmationdata text,hash text);""")
    ordinary = candidate("same-height", 1, "ab", False, 2)
    winner = candidate("same-height", 2, "cd", True, 2)
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    def bind(pool, target, row, wrong=False, previous=""):
        proof, claim, raw, original = row
        psql(legacy, f"""BEGIN;
SET LOCAL ROLE {role};
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='{pool}';
SET LOCAL beam_case.proof='{proof}';
SET LOCAL beam_case.claim='{claim}';
SET LOCAL beam_case.block_id='{target}';
SET LOCAL beam_case.previous_block_id='{previous}';
SET LOCAL beam_case.proof_hex='{raw}';
SET LOCAL beam_case.original_claim='{original}';
\\i {root / 'scripts/ops/bind-beam-legacy-claim.sql'}
COMMIT;""", failure="query returned no rows" if wrong else None)
    bind("same-height", 2, ordinary, wrong=True)
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET blockid=999 WHERE proofkey='{ordinary[0]}'")
    bind("same-height", 1, ordinary)
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    bind("same-height", 2, winner)
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET blockid=1 WHERE proofkey='{winner[0]}'")
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    bind("same-height", 2, winner, previous="1")
    psql(legacy, f"""SET ROLE {role}; INSERT INTO blocks SELECT 6,poolid,blockheight,miner,created,source,networkdifficulty,
        'orphaned','beam-late-credit-v1:2','{winner[2]}' FROM blocks WHERE id=2;
        UPDATE beam_proof_claims SET blockid=6 WHERE proofkey='{winner[0]}'""")
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    psql(legacy, f"SET ROLE {role}; DELETE FROM blocks WHERE id=6")
    bind("same-height", 2, winner)
    psql(legacy, migration)
    if psql(legacy, "SELECT proofkey FROM miningcore_beam_control.holds WHERE poolid='same-height'") != winner[0]:
        raise RuntimeError("Late negative hold did not identify only the released proof")
    archived_ordinary = candidate("archived", 3, "aa", False, 3)
    archived_winner = candidate("archived", 4, "cc", True, 3)
    overturned = candidate("corrected", 5, "ef", False, 3)
    bind("corrected", 5, overturned)
    bind("archived", 3, archived_ordinary)
    bind("archived", 4, archived_winner)
    for row in (archived_ordinary, archived_winner):
        psql(legacy, f"SET ROLE {role}; INSERT INTO shares(poolid,blockheight,miner,created,networkdifficulty,beamproof)"
             f" VALUES('archived',42,'finder',to_timestamp(0),4,'{row[0]}')")
    psql(legacy, f"SET ROLE {role}; ALTER TABLE beam_proof_claims ADD resolution smallint, ADD resolutionaudit jsonb; "
         "INSERT INTO beam_proof_claims(poolid,proofkey,claimkey,outcomes,resolution,resolutionaudit) "
         "SELECT 'test',n||':'||repeat('A',64),repeat('B',64),3,n,jsonb_build_object('prior',n) FROM generate_series(1,2) n")
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET resolution=2,resolutionaudit='{{}}' WHERE poolid='archived'")
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET resolution=2,resolutionaudit='{{}}',ordinaryposted=true WHERE poolid='corrected'")
    psql(legacy, migration, failure="independently reconcile")
    cases = [("test", f"{n}:{'A' * 64}", "B" * 64, verdict, [n, {"prior": n}])
             for n, verdict in enumerate(("accepted", "rejected"), 1)]
    cases += [("archived", row[0], row[1], "rejected", [2, {}]) for row in (archived_ordinary, archived_winner)]
    cases.append(("corrected", *overturned[:2], "accepted", [2, {}]))
    for index, (pool, proof, claim, verdict, snapshot) in enumerate(cases):
        record = json.dumps(snapshot)
        psql(legacy, f"""BEGIN;
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='{pool}';
SET LOCAL beam_case.proof='{proof}';
SET LOCAL beam_case.claim='{claim}';
SET LOCAL beam_case.case_id='{uuid.uuid4()}';
SET LOCAL beam_case.decision='{verdict}';
SET LOCAL beam_case.evidence_sha256='{'c' * 64}';
SET LOCAL beam_case.legacy_record='{record}';
SET LOCAL beam_case.ledger_review='all origins, balances and wallet batches reconciled';
\\i {archive}
GRANT SELECT ON miningcore_beam_control.legacy_archive TO {role};
COMMIT;""")
        if index == 0:
            psql(legacy, migration, failure="missing or changed")
    psql(legacy, migration, failure="Rejected historical deferred credit")
    psql(legacy, f"SET ROLE {role}; DELETE FROM shares WHERE poolid='archived' AND beamproof='{archived_winner[0]}'")
    psql(legacy, migration)
    psql(legacy, migration)
    if psql(legacy, "SELECT beamproof FROM shares WHERE poolid='archived'") != archived_ordinary[0]:
        raise RuntimeError("Migration removed legitimate ordinary credit")
    if psql(legacy, """SELECT count(*) FROM miningcore_beam_control.decisions d
        JOIN miningcore_beam_control.legacy_archive a USING(ledger,poolid,proofkey,claimkey)
        WHERE d.resolution=a.resolution AND d.resolutionaudit->'legacy'=a.original""") != str(len(cases)-1):
        raise RuntimeError("Reviewed historical decisions did not survive replay")
    if psql(legacy, """SELECT count(*) FROM miningcore_beam_control.holds h
        LEFT JOIN miningcore_beam_control.decisions d USING(ledger,poolid,proofkey,claimkey)
        WHERE h.poolid='corrected' AND d.resolution IS NULL""") != "1":
        raise RuntimeError("An overturned rejection released the wallet before repairing the orphan")
    # Minimal historical ledger now exposes the current resolver's row shape.
    psql(legacy, f"""SET ROLE {role}; ALTER TABLE blocks ADD type text, ADD reward numeric;
        UPDATE blocks SET type='beam-submission-uncertain',reward=0 WHERE poolid='corrected';
        ALTER TABLE shares ADD difficulty float8, ADD ipaddress text, ADD sharedifficulty float8,
          ADD actualdifficulty float8, ADD accountingid uuid, ADD accountingrole smallint, ADD rewardbasissatoshis bigint;""")
    resolution = f"""BEGIN;
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='corrected';
SET LOCAL beam_case.proof='{overturned[0]}';
SET LOCAL beam_case.claim='{overturned[1]}';
SET LOCAL beam_case.block_id='5';
SET LOCAL beam_case.proof_hex='{overturned[2]}';
SET LOCAL beam_case.original_claim='{overturned[3]}';
SET LOCAL beam_case.case_id='{uuid.uuid4()}';
SET LOCAL beam_case.evidence_sha256='{'a' * 64}';
SET LOCAL beam_case.decision='accepted';
SET LOCAL beam_case.ledger_review='all origins, balances and wallet batches reconciled';
\\i {root / 'scripts/ops/resolve-beam-outcome.sql'}
COMMIT;"""
    psql(legacy, resolution)
    psql(legacy, resolution, failure="open registered Beam hold")
    if psql(legacy, """SELECT count(*) FROM blocks b JOIN miningcore_beam_control.decisions d USING(poolid)
        WHERE b.poolid='corrected' AND b.status='pending' AND b.type IS NULL AND b.reward=0 AND d.resolution=1""") != "1":
        raise RuntimeError("Verified overturned orphan did not return once to normal maturity")
finally:
    psql(base, f"DROP DATABASE {fresh}; DROP DATABASE {legacy}; DROP ROLE {role};")
print("PASS: atomic install, exact historical bindings, same-height proof separation and adjudicated credit migration")
