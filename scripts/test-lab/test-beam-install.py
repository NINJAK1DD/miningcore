#!/usr/bin/env python3
"""Run with scripts/test-lab/with-postgres.sh on a private disposable cluster."""
import json
import hashlib
import os
from pathlib import Path
import select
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
    for db in (fresh, legacy):
        psql(db, "ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC")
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

    check = ("-f", str(root / "scripts/ops/check-ordinary-reward-cutover.sql"))
    inventory = ("-v", f"expected_database={fresh}", "-v", "pool_id=ordinary", *check)
    psql(fresh, args=check, failure="expected_database")
    psql(fresh, args=inventory)
    migration = ("-f", str(sql / "add_ordinary_reward_policy.sql"))
    for name, definition in (
        ("custodial_credit", "UNIQUE INDEX idx_blocks_custodial_credit ON blocks(poolid,blockheight) WHERE status='confirmed' AND type='bitcoin-direct'"),
        ("custodial_credit", "UNIQUE INDEX idx_blocks_custodial_credit ON blocks(blockheight,poolid) WHERE status='confirmed' AND ordinaryrewardpolicy IS NOT NULL AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'"),
        ("round_unresolved", "INDEX idx_blocks_round_unresolved ON blocks(poolid,created,id) WHERE status='pending'"),
    ):
        psql(fresh, f"DROP INDEX idx_blocks_{name}; CREATE {definition}")
        for _ in range(2):
            psql(fresh, args=migration, failure="Incompatible idx_blocks")
        psql(fresh, f"DROP INDEX idx_blocks_{name}")
        psql(fresh, args=migration)
    psql(fresh, """ALTER TABLE blocks DROP COLUMN ordinaryrewardpolicy;
        INSERT INTO blocks(poolid,blockheight,created,status,type,miner,networkdifficulty,transactionconfirmationdata)
        VALUES ('ordinary',101,now(),'pending',NULL,'dan',1,'proof'),
               ('ordinary',102,now(),'quarantined','bitcoin-direct','alice',1,'other')""")
    for attempt in range(3):
        rows = psql(fresh, args=inventory, failure="Unresolved ordinary or merged rewards")
        if rows.count("UNKNOWN") != 2 or "pending" not in rows or "quarantined" not in rows:
            raise RuntimeError("Cutover check missed ordinary liabilities or inferred historical terms")
        psql(fresh, args=("-f", str(sql / "add_ordinary_reward_policy.sql")))

    psql(fresh, """INSERT INTO blocks(poolid,blockheight,created,status,type,miner,networkdifficulty,transactionconfirmationdata)
        VALUES ('ordinary',103,now(),'confirmed',NULL,'dan',1,'proof'),
               ('ordinary',103,now(),'confirmed','bitcoin-direct','alice',1,'other')""")
    psql(fresh, args=inventory, failure="Duplicate custodial credits")
    stamped = """INSERT INTO blocks(poolid,blockheight,created,status,type,miner,networkdifficulty,
                 transactionconfirmationdata,ordinaryrewardpolicy)
                 VALUES ('ordinary',104,now(),'confirmed',NULL,'dan',1,'proof','ordinary-v2:SOLO:'||repeat('A',64))"""
    psql(fresh, stamped)
    psql(fresh, stamped.replace("NULL", "'bitcoin-direct'"), failure="idx_blocks_custodial_credit")

    # Restore the affected data into a freshly registered ledger, not the
    # original control tables (physical object IDs belong to one database).
    restored = "restored_" + suffix
    psql(base, f"CREATE DATABASE {restored}")
    try:
        psql(restored, args=install)
        psql(fresh, """INSERT INTO beam_receipt_gate(poolid) VALUES ('shared'),('solo'),('unknown');
            INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
                SELECT poolid,102,now(),'confirmed',1,'paid' FROM beam_receipt_gate;
            INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
                SELECT poolid,101,now()+interval '1 minute','quarantined',1,'late' FROM beam_receipt_gate;
            INSERT INTO beam_journal_receipts(poolid,receipt,record,height,observed)
                SELECT poolid,'future','fixture',103,NULL FROM beam_receipt_gate;
            INSERT INTO beam_receipt_windows(poolid,height,revision,allocatedmarker,soloallocation)
                SELECT poolid,blockheight,0,jsonb_build_array('ordinary-v1',id,lower(hash),transactionconfirmationdata)::text,
                    CASE WHEN poolid<>'unknown' THEN poolid='solo' END FROM blocks
                WHERE status='confirmed' AND poolid IN (SELECT poolid FROM beam_receipt_gate)""")
        dump = subprocess.check_output(["pg_dump", "--data-only", "-t", "public.blocks",
            "-t", "public.beam_receipt_gate", "-t", "public.beam_receipt_windows",
            "-t", "public.beam_journal_receipts", fresh], env=env, text=True)
        psql(restored, dump)
        if psql(restored, args=("-f", str(root / "scripts/ops/report-beam-holds.sql"))).splitlines() != ["shared|2", "unknown|2"]:
            raise RuntimeError("Beam shared/unknown holds or SOLO exemption lost on logical restore")
    finally:
        psql(base, f"DROP DATABASE {restored}")

    psql(legacy, f"SET ROLE {role}; CREATE TABLE shares(poolid text,blockheight bigint,miner text,"
         "created timestamptz,source text,networkdifficulty float8,difficulty float8,ipaddress text,sharedifficulty float8,"
         "actualdifficulty float8,accountingid uuid,accountingrole smallint,rewardbasissatoshis bigint);")
    migration = f"SET ROLE {role};\n\\i {sql / 'add_beam_receipts.sql'}\n"
    def report():
        return psql(legacy, f"SET ROLE {role};\n\\i {root / 'scripts/ops/report-beam-holds.sql'}\n").splitlines()
    psql(legacy, migration)
    # Upgrade the pre-policy layout with no defaults or invented historical policy.
    psql(legacy, """ALTER TABLE beam_receipt_windows DROP COLUMN soloallocation;
        INSERT INTO beam_receipt_gate(poolid) VALUES ('pre-policy');
        INSERT INTO beam_receipt_windows(poolid,height,revision) VALUES ('pre-policy',1,1)""")
    psql(legacy, migration)
    if psql(legacy, "SELECT soloallocation IS NULL FROM beam_receipt_windows WHERE poolid='pre-policy'") != "t":
        raise RuntimeError("Legacy migration invented an allocation policy")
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
        miner text,created timestamptz,source text,networkdifficulty float8,status text,transactionconfirmationdata text,hash text,
        type text,reward numeric);""")
    ordinary = candidate("same-height", 1, "ab", False, 2)
    winner = candidate("same-height", 2, "cd", True, 2)
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    def bind(pool, target, row, wrong=False, previous="", failure=None, duplicate=""):
        proof, claim, raw, original = row
        psql(legacy, f"""BEGIN;
SET LOCAL ROLE {role};
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='{pool}';
SET LOCAL beam_case.proof='{proof}';
SET LOCAL beam_case.claim='{claim}';
SET LOCAL beam_case.block_id='{target}';
SET LOCAL beam_case.previous_block_id='{previous}';
SET LOCAL beam_case.duplicate_block_id='{duplicate}';
SET LOCAL beam_case.proof_hex='{raw}';
SET LOCAL beam_case.original_claim='{original}';
SET LOCAL beam_case.weight_text='2';
\\i {root / 'scripts/ops/bind-beam-legacy-claim.sql'}
COMMIT;""", failure="query returned no rows" if wrong else failure)
    bind("same-height", 2, ordinary, wrong=True)
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET blockid=999 WHERE proofkey='{ordinary[0]}'")
    bind("same-height", 1, ordinary)
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    bind("same-height", 2, winner)
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET blockid=1 WHERE proofkey='{winner[0]}'")
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    bind("same-height", 2, winner, previous="1")
    psql(legacy, f"""SET ROLE {role}; INSERT INTO blocks SELECT 6,poolid,blockheight,miner,created,source,networkdifficulty,
        'orphaned','beam-late-credit-v1:2','{winner[2]}','beam-submission-uncertain',0 FROM blocks WHERE id=2;
        UPDATE beam_proof_claims SET blockid=6 WHERE proofkey='{winner[0]}'""")
    psql(legacy, migration, failure="Unbound historical Beam rejection")
    bind("same-height", 2, winner, failure="inconsistent Beam claim binding")
    psql(legacy, f"SET ROLE {role}; UPDATE blocks SET reward=1 WHERE id=6")
    bind("same-height", 2, winner, previous="6", failure="inconsistent Beam claim binding")
    psql(legacy, f"SET ROLE {role}; UPDATE blocks SET reward=0 WHERE id=6")
    snapshot_sql = "SELECT jsonb_agg(to_jsonb(b) ORDER BY id) FROM blocks b WHERE id IN (2,6)"
    both_rows = psql(legacy, snapshot_sql)
    bind("same-height", 2, winner, previous="6")
    for locator in ("NULL", "2", "999"):
        psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET blockid={locator},legacysupersession=NULL WHERE proofkey='{winner[0]}'")
        bind("same-height", 2, winner, failure="name the unpaid duplicate")
        bind("same-height", 2, winner, duplicate="1", failure="name the unpaid duplicate")
        bind("same-height", 2, winner, duplicate="6")
        bind("same-height", 2, winner)  # idempotent audit
        if psql(legacy, f"SELECT blockid=2 AND legacysupersession->>'previous'='6' FROM beam_proof_claims WHERE proofkey='{winner[0]}'") != "t":
            raise RuntimeError("Independent duplicate locator was lost")
    psql(legacy, migration)
    if psql(legacy, snapshot_sql) != both_rows:
        raise RuntimeError("Binding changed original block evidence")
    if psql(legacy, "SELECT proofkey FROM miningcore_beam_control.holds WHERE poolid='same-height'") != winner[0]:
        raise RuntimeError("Late negative hold did not identify only the released proof")
    archived_ordinary = candidate("archived-ordinary", 3, "aa", False, 3)
    archived_winner = candidate("archived", 4, "cc", True, 3)
    overturned = candidate("corrected", 5, "ef", False, 3)
    bind("corrected", 5, overturned)
    bind("archived-ordinary", 3, archived_ordinary)
    bind("archived", 4, archived_winner)
    psql(legacy,"UPDATE blocks SET status='confirmed',hash=repeat('a',64),reward=1 WHERE id=3")
    for pool, row in (("archived-ordinary", archived_ordinary), ("archived", archived_winner)):
        psql(legacy, f"SET ROLE {role}; INSERT INTO shares(poolid,blockheight,miner,created,networkdifficulty,difficulty,beamproof)"
             f" VALUES('{pool}',42,'finder',to_timestamp(0),4,2,'{row[0]}')")
    psql(legacy, f"SET ROLE {role}; ALTER TABLE beam_proof_claims ADD resolution smallint, ADD resolutionaudit jsonb")
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET resolution=2,resolutionaudit='{{}}' WHERE poolid IN ('archived','archived-ordinary')")
    psql(legacy, f"SET ROLE {role}; UPDATE beam_proof_claims SET resolution=2,resolutionaudit='{{}}',ordinaryposted=true WHERE poolid='corrected'")
    psql(legacy, migration, failure="independently reconcile")
    cases = [(pool, row[0], row[1], "rejected", [2, {}]) for pool, row in
             (("archived-ordinary", archived_ordinary), ("archived", archived_winner))]
    cases.append(("corrected", *overturned[:2], "accepted", [2, {}]))
    for index, (pool, proof, claim, verdict, snapshot) in enumerate(cases):
        record = json.dumps(snapshot)
        target = (3, 4, 5)[index]
        marker = psql(legacy, f"SELECT transactionconfirmationdata FROM blocks WHERE id={target}")
        archive_review = f"""BEGIN;
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='{pool}';
SET LOCAL beam_case.proof='{proof}';
SET LOCAL beam_case.claim='{claim}';
SET LOCAL beam_case.case_id='{uuid.uuid4()}';
SET LOCAL beam_case.decision='{verdict}';
SET LOCAL beam_case.evidence_sha256='{'c' * 64}';
SET LOCAL beam_case.legacy_record='{record}';
SET LOCAL beam_case.block_id='{target}';
SET LOCAL beam_case.previous_marker='{marker}';
SET LOCAL beam_case.previous_status='{"confirmed" if index < 2 else "orphaned"}';
SET LOCAL beam_case.ledger_review='all origins, balances and wallet batches reconciled';
\\i {archive}
GRANT SELECT ON miningcore_beam_control.legacy_archive TO {role};
COMMIT;"""
        psql(legacy, archive_review)
        if index == 0:
            # Shape of a backup taken by the old tool after archival but before
            # import. Only the original historical audit exists at this point.
            psql(legacy, "ALTER TABLE miningcore_beam_control.legacy_archive DROP COLUMN binding_review; "
                 "UPDATE miningcore_beam_control.legacy_archive SET resolutionaudit=resolutionaudit-'previous_status'")
            prior_sql = "SELECT resolutionaudit::text FROM miningcore_beam_control.legacy_archive"
            prior = psql(legacy, prior_sql)
            new_review = archive_review.replace(json.loads(prior)["case"], str(uuid.uuid4()))
            psql(legacy, new_review.replace("='rejected'", "='accepted'"), failure="original evidence retained")
            psql(legacy, new_review)
            psql(legacy, new_review, failure="already has a binding review")
            if psql(legacy, prior_sql) != prior:
                raise RuntimeError("Supplemental review replaced the historical audit")
            psql(legacy, migration, failure="missing or changed")
    psql(legacy, migration, failure="Rejected historical deferred credit")
    psql(legacy, f"SET ROLE {role}; DELETE FROM shares WHERE poolid='archived' AND beamproof='{archived_winner[0]}'")
    psql(legacy, migration)
    psql(legacy, migration)
    if psql(legacy, "SELECT beamproof FROM shares WHERE poolid='archived-ordinary'") != archived_ordinary[0]:
        raise RuntimeError("Migration removed legitimate ordinary credit")
    if "archived|1" in report() or "same-height|1" not in report() or "corrected|1" not in report():
        raise RuntimeError("Hold report did not distinguish imported decisions from open holds")
    archive_sql = "SELECT resolutionaudit FROM miningcore_beam_control.decisions WHERE poolid='archived' ORDER BY proofkey"
    archived_before = psql(legacy, archive_sql)
    psql(legacy, f"SET ROLE {role}; INSERT INTO shares(poolid,beamproof) VALUES('archived','{archived_winner[0]}')")
    psql(legacy, migration, failure="Stale protected Beam decision")
    if "archived|1" not in report():
        raise RuntimeError("Stale imported rejection was missing from the operator report")
    if psql(legacy, archive_sql) != archived_before:
        raise RuntimeError("Migration rewrote an imported decision")
    psql(legacy, f"SET ROLE {role}; DELETE FROM shares WHERE poolid='archived' AND beamproof='{archived_winner[0]}'")
    if psql(legacy, """SELECT count(*) FROM miningcore_beam_control.decisions d
        JOIN miningcore_beam_control.legacy_archive a USING(ledger,poolid,proofkey,claimkey)
        WHERE d.resolution=a.resolution AND d.resolutionaudit->'legacy'=a.original""") != str(len(cases)-1):
        raise RuntimeError("Reviewed historical decisions did not survive replay")
    if psql(legacy, """SELECT count(*) FROM miningcore_beam_control.holds h
        LEFT JOIN miningcore_beam_control.decisions d USING(ledger,poolid,proofkey,claimkey)
        WHERE h.poolid='corrected' AND d.resolution IS NULL""") != "1":
        raise RuntimeError("An overturned rejection released the wallet before repairing the orphan")
    # Minimal historical ledger now exposes the current resolver's row shape.
    psql(legacy, f"""SET ROLE {role};
        UPDATE blocks SET type='beam-submission-uncertain',reward=0 WHERE poolid='corrected'""")
    resolution = f"""BEGIN;
SET LOCAL beam_case.database='{legacy}';
SET LOCAL beam_case.pool='corrected';
SET LOCAL beam_case.proof='{overturned[0]}';
SET LOCAL beam_case.claim='{overturned[1]}';
SET LOCAL beam_case.block_id='5';
SET LOCAL beam_case.proof_hex='{overturned[2]}';
SET LOCAL beam_case.original_claim='{overturned[3]}';
SET LOCAL beam_case.weight_text='2';
SET LOCAL beam_case.case_id='{uuid.uuid4()}';
SET LOCAL beam_case.evidence_sha256='{'a' * 64}';
SET LOCAL beam_case.decision='accepted';
SET LOCAL beam_case.ledger_review='all origins, balances and wallet batches reconciled';
\\i {root / 'scripts/ops/resolve-beam-outcome.sql'}
COMMIT;"""
    # A renamed registered ledger and a public copy can have identical case
    # keys and IDs. Refuse before changing either copy or the protected store.
    psql(legacy, f"""ALTER SCHEMA public RENAME TO original_ledger;
        CREATE SCHEMA public AUTHORIZATION {role}; SET ROLE {role};
        CREATE TABLE public.beam_proof_claims AS TABLE original_ledger.beam_proof_claims;
        CREATE TABLE public.blocks AS TABLE original_ledger.blocks;
        CREATE TABLE public.shares AS TABLE original_ledger.shares;
        CREATE TABLE public.beam_journal_receipts AS TABLE original_ledger.beam_journal_receipts""")
    psql(legacy, resolution, failure="not the registered Beam ledger")
    if psql(legacy, "SELECT count(*) FROM miningcore_beam_control.decisions WHERE poolid='corrected'") != "0":
        raise RuntimeError("Replacement schema released the original hold")
    psql(legacy, "DROP SCHEMA public CASCADE; ALTER SCHEMA original_ledger RENAME TO public")
    # Model a managed database/control owner with inherited ledger access, but
    # no system-catalog UPDATE or superuser status. Run the real repair script.
    admin = "managed_" + suffix
    psql(legacy, f"""CREATE ROLE {admin} INHERIT NOSUPERUSER; GRANT {role} TO {admin};
        ALTER DATABASE {legacy} OWNER TO {admin};
        ALTER SCHEMA miningcore_beam_control OWNER TO {admin};
        ALTER TABLE miningcore_beam_control.ledgers OWNER TO {admin};
        ALTER TABLE miningcore_beam_control.decisions OWNER TO {admin};
        GRANT SELECT ON miningcore_beam_control.legacy_archive TO {admin}""")
    if psql(legacy, f"SET SESSION AUTHORIZATION {admin}; SELECT has_any_column_privilege(current_user,'pg_catalog.pg_namespace','UPDATE')") != "f":
        raise RuntimeError("Managed fixture unexpectedly has catalog-write authority")
    # Interleave two actual sessions after binding the relations but before
    # checking the protected registry. The managed resolver must not follow
    # the public name to a replacement. No sleeps or catalog write privileges.
    procedure = (root / "scripts/ops/resolve-beam-outcome.sql").read_text()
    before, after = procedure.split("DO $resolve$\n", 1)
    with subprocess.Popen(["psql", "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", legacy], env=env,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) as repair:
        try:
            repair.stdin.write(f"SET SESSION AUTHORIZATION {admin};\n" + resolution.split("\\i ")[0] + before + "\n\\echo bound\n")
            repair.stdin.flush()
            if not select.select([repair.stdout], [], [], 10)[0] or repair.stdout.readline().strip() != "bound":
                raise RuntimeError("Resolver did not bind the registered relations")
            psql(legacy, f"""BEGIN; SET LOCAL lock_timeout='3s'; ALTER SCHEMA public RENAME TO original_ledger;
                CREATE SCHEMA public AUTHORIZATION {role}; SET LOCAL ROLE {role};
                CREATE TABLE public.beam_proof_claims AS TABLE original_ledger.beam_proof_claims; COMMIT;""")
            _, diagnostic = repair.communicate("DO $resolve$\n" + after + "\nCOMMIT;\n", timeout=10)
            if not repair.returncode or "not the registered Beam ledger" not in diagnostic:
                raise RuntimeError("Resolver failed to refuse concurrent ledger replacement: " + diagnostic)
        finally:
            if repair.poll() is None:
                repair.kill()
    psql(legacy, "DROP SCHEMA public CASCADE; ALTER SCHEMA original_ledger RENAME TO public")
    psql(legacy, f"SET SESSION AUTHORIZATION {admin};\n" + resolution)
    psql(legacy, f"""ALTER SCHEMA miningcore_beam_control OWNER TO CURRENT_USER;
        ALTER TABLE miningcore_beam_control.ledgers OWNER TO CURRENT_USER;
        ALTER TABLE miningcore_beam_control.decisions OWNER TO CURRENT_USER;
        ALTER DATABASE {legacy} OWNER TO {role}; REVOKE SELECT ON miningcore_beam_control.legacy_archive FROM {admin};
        DROP ROLE {admin}""")
    psql(legacy, resolution, failure="open registered Beam hold")
    winner_resolution = resolution.replace("='corrected'", "='same-height'").replace("='5'", "='2'").replace(
        "='accepted'", "='rejected'")
    for old, new in zip(overturned, winner):
        winner_resolution = winner_resolution.replace(old, new)
    def credit(action):
        psql(legacy, f"SET ROLE {role}; " + action)
    add_weight = f"INSERT INTO shares(poolid,beamproof,difficulty) VALUES('same-height','{winner[0]}',2)"
    credit(add_weight)
    psql(legacy, winner_resolution)
    psql(legacy, migration)
    psql(legacy, migration)
    audit = "SELECT resolutionaudit FROM miningcore_beam_control.decisions WHERE poolid='same-height'"
    decision = psql(legacy, audit)
    if psql(legacy, snapshot_sql) != both_rows or json.loads(decision)["preserved_duplicate"] != 6:
        raise RuntimeError("Resolution did not preserve and audit the original duplicate")
    credit(add_weight)
    psql(legacy, migration, failure="Stale protected Beam decision")
    credit("DELETE FROM shares WHERE poolid='same-height'")
    if psql(legacy, "SELECT proparallel FROM pg_proc WHERE oid='miningcore_beam_control.valid_decision(jsonb,smallint,jsonb,jsonb,jsonb[])'::regprocedure") != "u":
        raise RuntimeError("Decision validator must not open exception subtransactions in parallel workers")
    # Decide on a raw deferred proof, before maturity. Every reader must follow
    # this commitment (not merely the marker prefix) into the confirmed state.
    pending = candidate("decided-pending", 8, "df", True, 3)
    predicate = " WHERE id=8"
    pending_row = ("UPDATE blocks SET status='quarantined',type='beam-submission-uncertain',"
                   f"reward=0,hash='{pending[2]}',transactionconfirmationdata='beam-late-credit-v1:2'")
    credit(pending_row + predicate)
    bind("decided-pending", 8, pending)
    psql(legacy, f"INSERT INTO miningcore_beam_control.holds VALUES('public','decided-pending','{pending[0]}','{pending[1]}')")
    pending_resolution = resolution.replace("='corrected'", "='decided-pending'").replace("='5'", "='8'")
    for old, new in zip(overturned, pending):
        pending_resolution = pending_resolution.replace(old, new)
    psql(legacy, pending_resolution)
    released = "beam-released-v1:" + digest((pending[2] + ":beam-late-credit-v1:2").encode())
    confirmed = f"status='confirmed',hash='{'a' * 64}',transactionconfirmationdata='{released}'"
    for assignments, refusal in (
        ("status='pending',transactionconfirmationdata='beam-ready-v1:2'", None),
        ("type=NULL", "Stale protected Beam decision"),
        ("type='beam-submission-uncertain',transactionconfirmationdata='beam-ready-v1:3'", "Stale protected Beam decision"),
        (f"transactionconfirmationdata='beam-ready-v1:2',hash='{'0' * 224}'", "Stale protected Beam decision"),
        (confirmed, None),
        ("miner='another-finder'", "Unbound historical Beam rejection"),
        (f"miner='finder',transactionconfirmationdata='beam-released-v1:{'a' * 64}'", "Unbound historical Beam rejection"),
        (confirmed, None),
    ):
        credit("UPDATE blocks SET " + assignments + predicate)
        if any(line.startswith("decided-pending|") for line in report()) != (refusal is not None):
            raise RuntimeError("Incorrect hold after deferred proof transition: " + assignments.split("=")[0])
        psql(legacy, migration, failure=refusal)
    # The matching receipt row is still present. An untagged confirmed sibling
    # must also block; the tagged-only pre-backfill duplicate guard cannot see it.
    for marker, refusal in (("42", "Beam allocation receipt no longer matches"),
                            ("beam-accepted-v1:" + "D"*64, "Multiple confirmed Beam allocations"),
                            (released, "Multiple confirmed Beam allocations")):
        credit("INSERT INTO blocks(id,poolid,blockheight,status,transactionconfirmationdata,hash) "
               f"VALUES(98,'decided-pending',42,'confirmed','{marker}',repeat('c',64))")
        if "decided-pending|1" not in report():
            raise RuntimeError("Matching receipt concealed a second confirmed block")
        psql(legacy, migration, failure=refusal)
        credit("DELETE FROM blocks WHERE id=98")
    psql(legacy, migration)
    tagged = f"""INSERT INTO shares(poolid,beamproof,blockheight,created,miner,difficulty,networkdifficulty)
        VALUES('decided-pending','{pending[0]}',42,to_timestamp(0),'finder',2,4)"""
    credit(tagged)
    if any(line.startswith("decided-pending|") for line in report()):
        raise RuntimeError("One valid surviving released share was refused")
    for tamper in (tagged, "UPDATE shares SET difficulty=3 WHERE poolid='decided-pending'",
                   "UPDATE shares SET miner='wrong' WHERE poolid='decided-pending'",
                   pending_row + predicate):
        credit(tamper)
        if not any(line.startswith("decided-pending|") for line in report()):
            raise RuntimeError("Invalid deferred credit did not reopen hold")
        psql(legacy, migration, failure="Stale protected Beam decision")
        credit("DELETE FROM shares WHERE poolid='decided-pending'; UPDATE blocks SET " + confirmed + predicate)
        credit(tagged)
    credit("DELETE FROM shares WHERE poolid='decided-pending'")
    # A previous build decided against the wrong same-height locator. Exercise
    # the real bind procedure AFTER that decision; do not rewrite its evidence.
    stale_winner = candidate("stale", 7, "fc", True, 2)
    credit("UPDATE beam_proof_claims SET blockid=1 WHERE poolid='stale'")
    psql(legacy, f"""INSERT INTO miningcore_beam_control.holds VALUES('public','stale','{stale_winner[0]}','{stale_winner[1]}');
        INSERT INTO miningcore_beam_control.decisions VALUES('public','stale','{stale_winner[0]}','{stale_winner[1]}',2,
          jsonb_build_object('blockid',1,'case',gen_random_uuid()));
        INSERT INTO shares(poolid,beamproof,difficulty) VALUES('stale','{stale_winner[0]}',2)""")
    stale_sql = audit.replace("same-height", "stale")
    stale = psql(legacy, stale_sql)
    bind("stale", 7, stale_winner, previous="1")
    psql(legacy, migration, failure="Stale protected Beam decision")
    if "stale|1" not in report():
        raise RuntimeError("Stale rebound decision was missing from the operator report")
    if psql(legacy, stale_sql) != stale or psql(legacy, "SELECT difficulty FROM shares WHERE poolid='stale'") != "2":
        raise RuntimeError("Refused migration changed protected audit or original evidence")
    if psql(legacy, """SELECT count(*) FROM blocks b JOIN miningcore_beam_control.decisions d USING(poolid)
        WHERE b.poolid='corrected' AND b.status='pending' AND b.type IS NULL AND b.reward=0 AND d.resolution=1""") != "1":
        raise RuntimeError("Verified overturned orphan did not return once to normal maturity")
    # A pre-registry backup need not have an empty namespace at the old name.
    # The existence of that replacement table is not proof of ledger identity.
    psql(legacy, f"""INSERT INTO beam_proof_claims(poolid,proofkey,claimkey,outcomes) VALUES('hold-only','p','c',1);
        INSERT INTO miningcore_beam_control.holds VALUES('public','hold-only','p','c');
        DELETE FROM miningcore_beam_control.ledgers WHERE ledger='public';
        ALTER SCHEMA public RENAME TO prod;
        CREATE SCHEMA public AUTHORIZATION {role};
        SET ROLE {role}; CREATE TABLE public.shares (LIKE prod.shares);
        CREATE TABLE public.beam_proof_claims (LIKE prod.beam_proof_claims INCLUDING ALL);
        INSERT INTO public.beam_proof_claims SELECT * FROM prod.beam_proof_claims WHERE poolid<>'hold-only'""")
    for complete in (False, True):
        if complete:
            psql(legacy, f"SET ROLE {role}; INSERT INTO public.beam_proof_claims SELECT * FROM prod.beam_proof_claims WHERE poolid='hold-only'")
        psql(legacy, migration, failure="Ambiguous historical Beam ledger copies")
        psql(legacy, "SET search_path=prod; " + migration, failure="Ambiguous historical Beam ledger copies")
    if psql(legacy, "SELECT count(*) FROM miningcore_beam_control.ledgers") != "0" or psql(legacy, stale_sql) != stale:
        raise RuntimeError("Refused registration retained a mapping or rewrote a protected decision")

    # Independent old ledgers, including conflicts not yet in protected history.
    # Use a second database so unrelated earlier fixtures cannot supply a hold.
    pair = "pair_" + suffix
    psql(base, f"CREATE DATABASE {pair} OWNER {role}")
    owner = role
    psql(pair, f"SET ROLE {role}; CREATE TABLE shares(poolid text,blockheight bigint,miner text)")
    psql(pair, migration)
    psql(pair, f"""DELETE FROM miningcore_beam_control.ledgers; CREATE SCHEMA independent AUTHORIZATION {owner};
        SET ROLE {owner}; CREATE TABLE independent.shares (LIKE public.shares INCLUDING ALL);
        CREATE TABLE independent.beam_proof_claims (LIKE public.beam_proof_claims INCLUDING ALL);
        INSERT INTO public.beam_proof_claims(poolid,proofkey,claimkey,outcomes) VALUES('shared','original','a',3);
        INSERT INTO independent.beam_proof_claims(poolid,proofkey,claimkey,outcomes) VALUES('shared','original','a',1)""")
    both = psql(pair, "SELECT 'public.beam_proof_claims'::regclass::oid||','||'independent.beam_proof_claims'::regclass::oid")
    checked = f"SET miningcore.reviewed_beam_ledger_pair='{both}'; "
    install_owner = f"SET ROLE {owner};\n\\i {sql / 'add_beam_receipts.sql'}\n"
    psql(pair, install_owner, failure="Ambiguous historical")
    psql(pair, checked + install_owner, failure="disjoint positive claim evidence")
    if psql(pair, "SELECT count(*) FROM miningcore_beam_control.ledgers") != "0":
        raise RuntimeError("Ambiguous initial registration committed")
    psql(pair, """UPDATE independent.beam_proof_claims SET proofkey='independent',outcomes=3;
        INSERT INTO miningcore_beam_control.holds VALUES('public','shared','original','a'),('independent','shared','independent','a')""")
    psql(pair, checked + install_owner)
    psql(pair, "SET search_path=independent; " + install_owner)
    if psql(pair, """SELECT count(*) FROM miningcore_beam_control.holds h JOIN miningcore_beam_control.ledgers l USING(ledger)
        WHERE h.poolid='shared' AND l.claims=format('%I.beam_proof_claims',l.ledger)::regclass""") != "2":
        raise RuntimeError("Independent registrations did not preserve both historical holds")
finally:
    psql(base, f"DROP DATABASE IF EXISTS pair_{suffix}")
    psql(base, f"DROP DATABASE {fresh}; DROP DATABASE {legacy}; DROP ROLE {role};")
print("PASS: atomic install, both registration orders, managed concurrent repair, historical bindings and adjudicated credit migration")
