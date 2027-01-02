"""Real psql review drill. Called only after the parent verifies the disposable cluster."""
from hashlib import sha256
import json
from pathlib import Path
import subprocess
import tempfile
from uuid import uuid4


def verify_relay_resolution(root, runtime, run, sql, check, container, scratch):
    scripts = root / "src/Miningcore/Persistence/Postgres/Scripts"
    resolver = root / "scripts/ops/resolve-relay-reward-hold.sql"
    rc3 = "8dc11d24a91b18e2cdc8ac3a6ada7e0ada91a5b1"
    schema = subprocess.check_output(["git", "show", rc3 + ":" + (scripts / "createdb.sql").relative_to(root).as_posix()],
                                     cwd=root)
    policy = "ordinary-v2:SOLO:" + "A" * 64
    proof = "b" * 64
    stamp = "2026-01-02T10:00:00.123456Z"

    with tempfile.TemporaryDirectory() as tmp:
        def stage(name, data):
            path = Path(tmp) / name
            path.write_bytes(data)
            if container:
                subprocess.run(["docker", "cp", str(path), container + ":" + scratch + "/" + name], check=True)
                return scratch + "/" + name
            return str(path)

        old = stage("rc3.sql", schema)
        for layout in ("direct", "zano", "ordinary", "solo", "winning", "solo+winning", "fresh"):
            db = "relay_" + uuid4().hex
            run("createdb", db)

            def psql(*args):
                return run("psql", "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", db, *args)

            if layout == "fresh":
                psql("-1", "-f", scripts / "createdb.sql")
            else:
                # The RC.3 script controls its own transaction.
                psql("-f", old)
                if layout == "direct":
                    # Check the documented repair on RC.3 itself; the .NET startup
                    # test exercises both direct opt-ins and the custodial control.
                    indexes = """SELECT count(*) FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
                        WHERE i.indrelid='public.blocks'::regclass AND i.indisvalid AND i.indisready AND i.indisunique
                        AND c.relname IN ('idx_blocks_auxpow_pool_hash','idx_blocks_auxpow_claim',
                            'idx_blocks_merged_parent_pool_hash','idx_blocks_bitcoin_direct_pool_hash')"""
                    check(sql(db, indexes), "4")
                    sql(db, "DROP INDEX public.idx_blocks_auxpow_claim")
                    psql("-f", scripts / "add_bitcoin_direct_solo.sql")
                    check(sql(db, indexes), "3")
                    psql("-f", scripts / "add_auxpow_block_idempotency.sql")
                    check(sql(db, indexes), "4")
                    continue
                if layout == "zano":
                    # Companion to ZanoSolo_HoldsLegacyLiabilitiesAndPaysOnlyBoundFinderOnce:
                    # the inventory can be clean without proving lifetime Zano terms.
                    inventory = ("-v", "expected_database=" + db, "-v", "pool_id=confirmed-legacy-zano",
                                 "-f", root / "scripts/ops/check-ordinary-reward-cutover.sql")
                    sql(db, """INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,created,transactionconfirmationdata)
                        VALUES('confirmed-legacy-zano',1,1,'confirmed',now(),'legacy')""")
                    psql(*inventory)
                psql("-1", "-f", scripts / "add_ordinary_reward_policy.sql")
                if layout == "zano":
                    psql(*inventory)
                    check(sql(db, """SELECT status, ordinaryrewardpolicy IS NULL FROM blocks
                        WHERE poolid='confirmed-legacy-zano'"""), "confirmed|t")
                    continue
                if "solo" in layout:
                    psql("-f", scripts / "add_merged_solo_entitlement.sql")
                if "winning" in layout:
                    psql("-f", scripts / "add_merged_winning_share.sql")
            psql("-c", f"SET miningcore.wallet_control_app_role='{runtime}'", "-f", scripts / "add_wallet_payout_control.sql")

            def marker(height):
                sql(db, f"""INSERT INTO blocks(poolid,blockheight,networkdifficulty,miner,status,type,hash,
                    transactionconfirmationdata,created) VALUES('btc',{height},1,'finder','quarantined',
                    'relay-reward-hold','{height:064x}','merged-conflict:relay-terms:'||repeat('a',64),'2026-03-01T00:00:00Z')""")
                return inspect()

            def inspect(precision=3):
                return json.loads(sql(db, f"""SET TIME ZONE 'UTC'; SET DateStyle='ISO, YMD';
                    SET extra_float_digits={precision};
                    SELECT jsonb_build_object('database',current_database(),'system',system_identifier::text,
                        'database_oid',(SELECT oid::text FROM pg_database WHERE datname=current_database()),
                        'blocks_oid','public.blocks'::regclass::oid::text,'original',to_jsonb(b),
                        'approved_by','lab-reviewer','inventory','all endpoints reconciled',
                        'reason','independent lab review','evidence_sha256',repeat('c',64))
                    FROM blocks b, pg_control_system() WHERE status='quarantined'"""))

            def resolve(review, reject=False, *, session="MDY", wrap=True, rehearse=False):
                raw = review if isinstance(review, str) else json.dumps(review)
                digest = sha256(raw.encode()).hexdigest()
                path = stage("review.json", raw.encode())
                before = sql(db, "SELECT jsonb_agg(to_jsonb(b) ORDER BY id) FROM blocks b")
                try:
                    zone = "Pacific/Auckland" if session == "MDY" else "America/Chicago"
                    verify = f"SELECT count(*) FROM public.blocks WHERE status='pending' AND created='{stamp}'::timestamptz"
                    result = psql(*(["-1"] if wrap else []), "-v", "approved_sha256=" + digest,
                                  "-c", f"SET DateStyle='SQL, {session}'; SET TIME ZONE '{zone}'; SET extra_float_digits=0",
                                  *(["-c", "SAVEPOINT rehearsal"] if rehearse else []),
                                  "-c", r"\set review `cat " + path + "`", "-f", resolver,
                                  *(["-c", verify, "-c", "ROLLBACK TO rehearsal"] if rehearse else []))
                except subprocess.CalledProcessError:
                    if not reject:
                        raise
                    check(sql(db, "SELECT jsonb_agg(to_jsonb(b) ORDER BY id) FROM blocks b"), before)
                    return
                if reject:
                    raise RuntimeError("invalid review changed " + layout)
                if rehearse:
                    check(result, "1")
                    check(sql(db, "SELECT jsonb_agg(to_jsonb(b) ORDER BY id) FROM blocks b"), before)
                    return
                check(sql(db, f"""SELECT substr(transactionconfirmationdata,16)::jsonb->>'document'
                    FROM blocks WHERE status='orphaned' AND id={review['original']['id']}"""), raw)
                return {str(review["original"]["id"]): digest}

            no = dict(marker(101), decision="no-entitlement")
            if layout == "ordinary":
                resolve(no, reject=True, wrap=False)
                resolve(dict(no, approved_by=False), reject=True)
                resolve(dict(no, reason="  "), reject=True)
                resolve(dict(no, candidate_id=1), reject=True)
                resolve('{"decision":"duplicate",' + json.dumps(no)[1:], reject=True)
                resolve(json.dumps(no).replace('"id":', '"id":0,"id":'), reject=True)
                resolve(json.dumps(no) + "\n", reject=True)
                sql(db, "ALTER TABLE blocks ADD winningaccountingid text")
                resolve(dict(inspect(), decision="no-entitlement"), reject=True)
                sql(db, "ALTER TABLE blocks DROP winningaccountingid")
            for column, value in (("winningaccountingid", "gen_random_uuid()"), ("mergedsoloentitlement", "false")):
                if column in no["original"]:
                    sql(db, f"UPDATE blocks SET {column}={value}")
                    resolve(dict(inspect(), decision="no-entitlement"), reject=True)
                    sql(db, f"UPDATE blocks SET {column}=NULL")
            stress = layout in ("ordinary", "fresh")
            if stress:
                # The two binary64 values collide under 15-digit serialization.
                sql(db, "UPDATE blocks SET networkdifficulty=123.45678901234561")
                rounded = dict(inspect(0), decision="no-entitlement")
                precise = dict(inspect(), decision="no-entitlement")
                sql(db, "UPDATE blocks SET networkdifficulty=123.45678901234567")
                check(inspect(0), {k:v for k,v in rounded.items() if k != "decision"})
                resolve(rounded, reject=True)
                resolve(precise, reject=True)
                no = dict(inspect(), decision="no-entitlement")
            history = resolve(no)
            repeat = dict(marker(101), decision="no-entitlement")
            resolve(repeat, reject=True)
            repeat["prior_resolutions"] = history
            if stress:
                audit_id = no["original"]["id"]
                sql(db, f"CREATE TABLE saved AS SELECT * FROM blocks WHERE id={audit_id}")
                for change in (
                    "jsonb_set(a,'{document}',to_jsonb((a->>'document') || ' '))",
                    "jsonb_set(a,'{review,reason}',to_jsonb('changed'::text))",
                    "a - 'document'",
                    "a - 'review'",
                    "jsonb_set(a,'{approved_sha256}',to_jsonb(repeat('0',64)))",
                ):
                    sql(db, f"""UPDATE blocks SET transactionconfirmationdata='relay-resolved:'||({change})::text
                        FROM (SELECT substr(transactionconfirmationdata,16)::jsonb a FROM saved) s WHERE id={audit_id}""")
                    resolve(repeat, reject=True)
                sql(db, f"""UPDATE blocks SET transactionconfirmationdata=saved.transactionconfirmationdata,
                    created=saved.created+interval '1 second' FROM saved WHERE blocks.id={audit_id}""")
                resolve(repeat, reject=True)
                sql(db, f"UPDATE blocks SET created=saved.created FROM saved WHERE blocks.id={audit_id}")
                # Both rows agree with one another, but not with the original
                # signed-off marker. The old pairwise checks alone would pass.
                sql(db, "UPDATE blocks SET miner='changed-finder'")
                resolve(dict(inspect(), decision="no-entitlement", prior_resolutions=history), reject=True)
                sql(db, "UPDATE blocks SET miner='finder'")
                resolve(dict(repeat, prior_resolutions={str(audit_id): "0"*64}), reject=True)
            resolve(dict(repeat, decision="restore-solo", policy=policy, coinbase_txid=proof, received_utc=stamp), reject=True)
            resolve(repeat)

            restore = dict(marker(102), decision="restore-solo", policy=policy, coinbase_txid=proof, received_utc=stamp)
            if layout == "ordinary":
                for invalid in ("01/02/2026 10:00", "yesterday", "2026-02-30T00:00:00Z", "2026-01-02T10:00:00",
                                "2026-01-02T10:00:00.1234567Z", "2026-01-02T24:00:00Z", None):
                    resolve(dict(restore, received_utc=invalid), reject=True)
                resolve({k:v for k,v in restore.items() if k != "policy"}, reject=True)
            resolve(restore, session="MDY", rehearse=True)
            prior = resolve(restore, session="DMY")
            candidate = int(sql(db, f"SELECT id FROM blocks WHERE status='pending' AND created='{stamp}'::timestamptz"))
            for attempt in range(6 if stress else 2):
                duplicate = dict(marker(102), decision="duplicate", candidate_id=candidate, policy=policy,
                                 coinbase_txid=proof, prior_resolutions=prior)
                if attempt == 1:
                    # The prior restore has matured. Neither the quarantine nor any
                    # historical approval or financial row may change on refusal.
                    for reward, progress in (("NULL", "1"), ("0", "1"), ("-1", "1"), ("'NaN'", "1"),
                                             ("10", "0"), ("10", "0.999999"), ("10", "1.01"), ("10", "'NaN'")):
                        sql(db, f"UPDATE blocks SET reward={reward}, confirmationprogress={progress} WHERE id={candidate}")
                        resolve(duplicate, reject=True)
                    sql(db, f"UPDATE blocks SET reward=10, confirmationprogress=1 WHERE id={candidate}")
                if stress and attempt < 2:
                    for delta in ("1 day", "-1 day", "1 microsecond"):
                        sql(db, f"UPDATE blocks SET created='{stamp}'::timestamptz+interval '{delta}' WHERE id={candidate}")
                        resolve(duplicate, reject=True)
                    sql(db, f"UPDATE blocks SET created='{stamp}', networkdifficulty=2 WHERE id={candidate}")
                    resolve(duplicate, reject=True)
                    sql(db, f"UPDATE blocks SET networkdifficulty=1 WHERE id={candidate}")
                if attempt > 1:
                    resolve(dict(duplicate, prior_resolutions=dict(list(prior.items())[1:])), reject=True)
                prior.update(resolve(duplicate, session="DMY" if attempt else "MDY"))
                if attempt == 0:
                    sql(db, f"UPDATE blocks SET status='confirmed', confirmationprogress=1, reward=10 WHERE id={candidate}")
            check(sql(db, "SELECT count(*) FROM blocks WHERE status IN ('pending','confirmed')"), "1")
            different = dict(marker(102), decision="duplicate", candidate_id=candidate, policy=policy,
                             coinbase_txid=proof, prior_resolutions=prior)
            sql(db, """INSERT INTO blocks(poolid,blockheight,networkdifficulty,miner,status,type,hash,
                transactionconfirmationdata,created) VALUES('btc',102,1,'other','orphaned','block',
                repeat('d',64),repeat('e',64),now())""")
            resolve(different, reject=True)
            print("Relay psql recovery passed:", layout)
