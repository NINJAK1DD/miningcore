-- Fresh administrator session, stopped writers, one explicit transaction.
SAVEPOINT beam_resolution;
SET LOCAL search_path=pg_catalog,pg_temp;
-- Security-invoker views bind the four base relations by OID at creation.
-- A namespace rename cannot redirect a later repair statement to a replacement.
CREATE TEMP VIEW beam_proof_claims WITH (security_invoker=true) AS SELECT * FROM public.beam_proof_claims;
CREATE TEMP VIEW blocks WITH (security_invoker=true) AS SELECT * FROM public.blocks;
CREATE TEMP VIEW shares WITH (security_invoker=true) AS SELECT * FROM public.shares;
CREATE TEMP VIEW beam_journal_receipts WITH (security_invoker=true) AS SELECT * FROM public.beam_journal_receipts;
-- Never invoke triggers or relations owned by the ledger role as administrator.
-- This private function is created, called and dropped in this transaction;
-- its SECURITY DEFINER identity is the restricted owner, NOT the administrator.
CREATE FUNCTION pg_temp.beam_apply_ledger(pool text,proof text,claim text,target bigint,decision text,original text)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET row_security=off AS $ledger$
DECLARE
    old_status text; old_marker text; withheld double precision; posted boolean;
    before_block pg_temp.blocks%ROWTYPE;
    final_block pg_temp.blocks%ROWTYPE;
    preserved pg_temp.blocks%ROWTYPE;
    supersession jsonb;
    original_mask smallint;
    rawproof text:=current_setting('beam_case.proof_hex',true);
    weight_text text:=current_setting('beam_case.weight_text',true);
    retired bigint[];
BEGIN
    IF EXISTS(SELECT FROM pg_temp.beam_journal_receipts j WHERE j.poolid=pool
        AND (j.proofkey IS NULL OR (j.proofkey=proof AND j.claimkey IS DISTINCT FROM claim)))
        OR EXISTS(SELECT FROM pg_temp.beam_proof_claims c WHERE c.poolid=pool AND c.proofkey=proof AND c.claimkey<>claim) THEN
        RAISE EXCEPTION 'Unresolved or competing claim: preserve the inbox and wallet hold';
    END IF;
    -- Provisional locator only. A missing/deleted legacy row and an existing
    -- binding both pass through exactly the same proof checks below, or the
    -- entire transaction rolls back. Never silently replace a live binding.
    UPDATE pg_temp.beam_proof_claims SET blockid=target
    WHERE poolid=pool AND proofkey=proof AND claimkey=claim AND outcomes IN (2,3)
        AND NOT EXISTS(SELECT FROM pg_temp.blocks WHERE id=beam_proof_claims.blockid);
    SELECT b.status,b.transactionconfirmationdata,c.withheldweight,c.ordinaryposted INTO STRICT old_status,old_marker,withheld,posted
    FROM pg_temp.beam_proof_claims c JOIN pg_temp.blocks b ON b.poolid=c.poolid AND b.id=c.blockid
    WHERE c.poolid=pool AND c.proofkey=proof AND c.claimkey=claim AND b.id=target
        AND c.outcomes IN (2,3)
        AND (b.status='confirmed' OR (b.status IN ('pending','quarantined','orphaned')
             AND coalesce(b.reward,0)=0 AND (b.type='beam-submission-uncertain' OR
                 (b.type IS NULL AND starts_with(b.transactionconfirmationdata,'beam-accepted-v1:')))))
    FOR UPDATE OF b,c;
    SELECT * INTO STRICT before_block FROM pg_temp.blocks WHERE id=target;
    -- A block ID is a locator, not evidence. Confirmed rows may have traded
    -- their physical proof for a header hash; only a commitment can replace it.
    IF rawproof IS NULL OR rawproof !~ '^[0-9A-Fa-f]{224}$'
        OR proof IS DISTINCT FROM before_block.blockheight::text||':'||upper(encode(sha256(decode(rawproof,'hex')),'hex'))
        OR claim IS DISTINCT FROM upper(encode(sha256(convert_to(original,'UTF8')),'hex'))
        OR jsonb_array_length(original::jsonb)<>5
        OR (before_block.miner,before_block.source,extract(epoch FROM before_block.created)*1000000+62135596800000000,
            before_block.networkdifficulty) IS DISTINCT FROM
            (original::jsonb->>0,original::jsonb->>1,(original::jsonb->>2)::numeric,(original::jsonb->>3)::float8)
        OR NOT coalesce((
            (lower(before_block.hash)=lower(rawproof) AND regexp_replace(old_marker,'^beam-ready-v1:','beam-late-credit-v1:')=original::jsonb->>4)
            OR (old_status='confirmed' AND before_block.hash ~ '^[0-9A-Fa-f]{64}$' AND starts_with(original::jsonb->>4,'beam-late-credit-v1:') AND
                old_marker='beam-released-v1:'||upper(encode(sha256(convert_to(lower(rawproof)||':'||(original::jsonb->>4),'UTF8')),'hex')))
            OR (old_status='confirmed' AND before_block.hash ~ '^[0-9A-Fa-f]{64}$' AND old_marker=original::jsonb->>4 AND
                old_marker='beam-accepted-v1:'||upper(encode(sha256(convert_to(lower(rawproof)||':beam-late-credit-v1:'||weight_text,'UTF8')),'hex')))
        ),false) THEN
        RAISE EXCEPTION 'Bound Beam block does not match the original proof and attribution; retain wallet hold';
    END IF;
    SELECT outcomes,legacysupersession INTO STRICT original_mask,supersession FROM pg_temp.beam_proof_claims
        WHERE poolid=pool AND proofkey=proof AND claimkey=claim;
    IF supersession IS NOT NULL THEN
        SELECT s.* INTO STRICT preserved FROM pg_temp.blocks s
        WHERE s.id=(supersession->>'previous')::bigint AND s.id<>target AND supersession->'canonical'=to_jsonb(target)
          AND old_status='confirmed' AND starts_with(old_marker,'beam-released-v1:')
          AND (s.poolid,s.blockheight,s.miner,s.source,s.created,s.networkdifficulty) IS NOT DISTINCT FROM
            (pool,before_block.blockheight,before_block.miner,before_block.source,before_block.created,before_block.networkdifficulty)
          AND lower(s.hash)=lower(rawproof) AND s.transactionconfirmationdata=original::jsonb->>4
          AND s.status='orphaned' AND s.type='beam-submission-uncertain' AND s.reward=0
          AND NOT EXISTS(SELECT FROM pg_temp.beam_proof_claims c WHERE c.blockid=s.id OR
              (c.blockid=target AND (c.poolid,c.proofkey,c.claimkey)<>(pool,proof,claim)))
        FOR UPDATE;
    END IF;
    IF EXISTS(SELECT FROM pg_temp.blocks paid WHERE paid.poolid=pool AND paid.blockheight=before_block.blockheight
        AND paid.id<>target AND paid.status='confirmed' AND (
            (starts_with(original::jsonb->>4,'beam-late-credit-v1:') AND paid.transactionconfirmationdata=
                'beam-released-v1:'||upper(encode(sha256(convert_to(lower(rawproof)||':'||(original::jsonb->>4),'UTF8')),'hex')))
            OR (starts_with(original::jsonb->>4,'beam-accepted-v1:') AND paid.transactionconfirmationdata=original::jsonb->>4))) THEN
        RAISE EXCEPTION 'Another confirmed block retains this Beam commitment; retain wallet hold';
    END IF;
    -- Retire only identical, unpaid quarantined copies. Anything else with
    -- this physical proof requires independent attribution; never hide it.
    IF EXISTS(SELECT FROM pg_temp.blocks s JOIN pg_temp.blocks b ON b.id=target
        WHERE s.poolid=pool AND s.id<>target AND s.id IS DISTINCT FROM preserved.id AND s.blockheight=b.blockheight
          AND CASE WHEN s.hash ~ '^[0-9A-Fa-f]+$' AND length(s.hash)%2=0 THEN
            proof=s.blockheight::text||':'||upper(encode(sha256(decode(s.hash,'hex')),'hex')) ELSE false END
          AND NOT (s.status='quarantined' AND s.type IS NOT DISTINCT FROM 'beam-submission-uncertain'
            AND (s.miner,s.source,s.created,s.networkdifficulty,lower(s.hash),
              regexp_replace(s.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:'))
                IS NOT DISTINCT FROM (b.miner,b.source,b.created,b.networkdifficulty,lower(b.hash),
              regexp_replace(b.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:'))
            AND coalesce(s.reward,0)=0 AND NOT EXISTS(SELECT FROM pg_temp.beam_proof_claims WHERE blockid=s.id))) THEN
        RAISE EXCEPTION 'Non-identical or independently bound Beam proof row; retain the hold';
    END IF;
    SELECT array_agg(s.id) INTO retired FROM pg_temp.blocks s WHERE s.poolid=pool AND s.id<>target
        AND s.blockheight=before_block.blockheight AND lower(s.hash)=lower(before_block.hash)
        AND s.status='quarantined';
    DELETE FROM pg_temp.blocks s USING pg_temp.blocks b WHERE b.id=target AND s.id<>target
        AND s.poolid=b.poolid AND s.blockheight=b.blockheight AND s.status='quarantined'
        AND s.type='beam-submission-uncertain' AND coalesce(s.reward,0)=0
        AND (s.miner,s.source,s.created,s.networkdifficulty,lower(s.hash),
          regexp_replace(s.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:'))
          IS NOT DISTINCT FROM (b.miner,b.source,b.created,b.networkdifficulty,lower(b.hash),
          regexp_replace(b.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:'))
        AND starts_with(proof,b.blockheight::text||':') AND CASE WHEN b.hash ~ '^[0-9A-Fa-f]+$' AND length(b.hash)%2=0 THEN
            split_part(proof,':',2)=upper(encode(sha256(decode(b.hash,'hex')),'hex')) ELSE false END
        AND NOT EXISTS(SELECT FROM pg_temp.beam_proof_claims WHERE blockid=s.id);
    IF starts_with(old_marker,'beam-accepted-v1:') AND posted IS NULL AND NOT EXISTS(
        SELECT FROM pg_temp.shares WHERE poolid=pool AND beamproof=proof) THEN
        RAISE EXCEPTION 'No durable ordinary credit history: reconcile historical posting before releasing the hold';
    END IF;
    IF (posted IS FALSE)<>(withheld IS NOT NULL) THEN
        RAISE EXCEPTION 'Inconsistent ordinary credit history';
    END IF;
    IF withheld IS NOT NULL THEN
        -- Use the recorder's exact round-trip weight spelling, not a PostgreSQL
        -- rendering of binary64. Both independent digests must match.
        IF rawproof IS NULL OR rawproof !~ '^[0-9a-fA-F]{224}$' OR weight_text IS NULL
            OR weight_text !~ '^[0-9]+([.][0-9]+)?([Ee][+-]?[0-9]+)?$'
            OR weight_text::float8 IS DISTINCT FROM withheld OR NOT (withheld>0 AND withheld<=before_block.networkdifficulty AND withheld<'Infinity'::float8)
            OR proof IS DISTINCT FROM before_block.blockheight::text||':'||upper(encode(sha256(decode(rawproof,'hex')),'hex'))
            OR old_marker IS DISTINCT FROM 'beam-accepted-v1:'||upper(encode(sha256(convert_to(lower(rawproof)||':beam-late-credit-v1:'||weight_text,'UTF8')),'hex')) THEN
            RAISE EXCEPTION 'Withheld Beam credit does not match original proof, attribution and weight';
        END IF;
        IF NOT starts_with(old_marker,'beam-accepted-v1:') OR EXISTS(
            SELECT FROM pg_temp.shares WHERE poolid=pool AND beamproof=proof) THEN
            RAISE EXCEPTION 'Withheld ordinary credit conflicts with the share ledger';
        END IF;
        -- Restore only credit known never to have been posted. A rejected
        -- block still earned this ordinary share. Absence from shares is not evidence.
        INSERT INTO pg_temp.shares(poolid,blockheight,miner,difficulty,networkdifficulty,source,created,ipaddress,beamproof)
        SELECT poolid,blockheight,miner,withheld,networkdifficulty,source,created,'',proof FROM pg_temp.blocks WHERE id=target;
        UPDATE pg_temp.beam_proof_claims SET withheldweight=NULL,ordinaryposted=true WHERE poolid=pool AND proofkey=proof AND claimkey=claim;
    ELSIF decision='rejected' AND starts_with(old_marker,'beam-released-v1:') THEN
        -- Do not reverse past balances; exclude this deferred weight from future reward windows.
        DELETE FROM pg_temp.shares WHERE poolid=pool AND beamproof=proof;
    END IF;
    IF old_status <> 'confirmed' THEN
        UPDATE pg_temp.blocks SET status=CASE decision WHEN 'accepted' THEN 'pending' ELSE 'orphaned' END,
            type=CASE WHEN decision='accepted' AND starts_with(old_marker,'beam-accepted-v1:') THEN NULL ELSE type END,
            reward=0, transactionconfirmationdata=regexp_replace(old_marker,'^beam-ready-v1:','beam-late-credit-v1:')
        WHERE id=target;
    END IF;
    -- Release only an inbox entry whose original was materialized and whose
    -- definitive observations are retained. Never consume a different claim.
    DELETE FROM pg_temp.beam_journal_receipts WHERE poolid=pool AND proofkey=proof AND claimkey=claim
        AND observed IS NOT NULL AND accepted IS NOT NULL AND NOT outcomepending
        AND materializedminer=(SELECT miner FROM pg_temp.blocks WHERE id=target);
    UPDATE pg_temp.beam_proof_claims SET legacyproof=lower(rawproof),legacyoriginal=original,legacyweighttext=weight_text
        WHERE poolid=pool AND proofkey=proof AND claimkey=claim;
    SET CONSTRAINTS ALL IMMEDIATE;
    -- Ledger-side DML may be suppressed or rewritten without a SQL error.
    -- Inspect the final state before returning authority to the decision writer.
    SELECT * INTO STRICT final_block FROM pg_temp.blocks WHERE id=target;
    IF old_status<>'confirmed' THEN
        before_block.status:=CASE decision WHEN 'accepted' THEN 'pending' ELSE 'orphaned' END;
        IF decision='accepted' AND starts_with(old_marker,'beam-accepted-v1:') THEN before_block.type:=NULL; END IF;
        before_block.reward:=0;
        before_block.transactionconfirmationdata:=regexp_replace(old_marker,'^beam-ready-v1:','beam-late-credit-v1:');
    END IF;
    IF final_block IS DISTINCT FROM before_block OR EXISTS(SELECT FROM pg_temp.blocks WHERE id=ANY(retired))
        OR (preserved.id IS NOT NULL AND NOT EXISTS(SELECT FROM pg_temp.blocks b WHERE b.id=preserved.id AND b IS NOT DISTINCT FROM preserved))
        OR (preserved.id IS NOT NULL AND EXISTS(SELECT FROM pg_temp.beam_proof_claims c WHERE c.blockid=preserved.id OR
            (c.blockid=target AND (c.poolid,c.proofkey,c.claimkey)<>(pool,proof,claim))))
        OR EXISTS(SELECT FROM pg_temp.blocks b WHERE b.poolid=pool AND b.id<>target AND b.id IS DISTINCT FROM preserved.id AND b.blockheight=final_block.blockheight
            AND CASE WHEN b.hash ~ '^[0-9A-Fa-f]{224}$' THEN
                proof=b.blockheight::text||':'||upper(encode(sha256(decode(b.hash,'hex')),'hex')) ELSE false END)
        OR NOT EXISTS(SELECT FROM pg_temp.beam_proof_claims WHERE poolid=pool AND proofkey=proof AND claimkey=claim
            AND blockid=target AND outcomes=original_mask AND withheldweight IS NULL
            AND legacyproof=lower(rawproof) AND legacyoriginal=original AND legacyweighttext IS NOT DISTINCT FROM weight_text
            AND legacysupersession IS NOT DISTINCT FROM supersession
            AND ordinaryposted IS NOT DISTINCT FROM (CASE WHEN withheld IS NOT NULL THEN true ELSE posted END))
        OR (decision='rejected' AND starts_with(old_marker,'beam-released-v1:') AND
            EXISTS(SELECT FROM pg_temp.shares WHERE poolid=pool AND beamproof=proof))
        OR (withheld IS NOT NULL AND NOT (SELECT count(*)=1 AND count(*) FILTER(WHERE
            (s.miner,s.source,s.created,s.blockheight,s.networkdifficulty,s.difficulty) IS NOT DISTINCT FROM
            (final_block.miner,final_block.source,final_block.created,final_block.blockheight,final_block.networkdifficulty,withheld)
            AND s.sharedifficulty IS NULL AND s.actualdifficulty IS NULL AND s.accountingid IS NULL
            AND s.accountingrole IS NULL AND s.rewardbasissatoshis IS NULL)=1
            FROM pg_temp.shares s WHERE s.poolid=pool AND s.beamproof=proof))
        OR EXISTS(SELECT FROM pg_temp.beam_journal_receipts WHERE poolid=pool AND proofkey=proof AND claimkey=claim
            AND observed IS NOT NULL AND accepted IS NOT NULL AND NOT outcomepending AND materializedminer=final_block.miner) THEN
        RAISE EXCEPTION 'Beam ledger repair not verified; retain wallet hold';
    END IF;
    IF NOT EXISTS(SELECT FROM pg_temp.beam_proof_claims c JOIN pg_temp.blocks b ON b.id=c.blockid AND b.poolid=c.poolid
        WHERE (c.poolid,c.proofkey,c.claimkey)=(pool,proof,claim) AND miningcore_beam_control.valid_decision(
            jsonb_build_object('blockid',target,'previous_status',old_status,'previous_marker',old_marker,'restored_weight',withheld),
            (CASE decision WHEN 'accepted' THEN 1 ELSE 2 END)::smallint,to_jsonb(b),to_jsonb(c),
            ARRAY(SELECT to_jsonb(s) FROM pg_temp.shares s WHERE s.poolid=pool AND s.beamproof=proof LIMIT 2))) THEN
        RAISE EXCEPTION 'Beam ledger repair not verified; check original attribution, weight and surviving credit';
    END IF;
    RETURN jsonb_build_object('previous_status',old_status,'previous_marker',old_marker,'restored_weight',withheld,
        'verified_weight',CASE WHEN starts_with(old_marker,'beam-accepted-v1:') THEN weight_text::float8 END,
        'preserved_duplicate',preserved.id);
END
$ledger$;

DO $resolve$
DECLARE
    pool text := current_setting('beam_case.pool');
    proof text := current_setting('beam_case.proof');
    claim text := current_setting('beam_case.claim');
    target bigint := current_setting('beam_case.block_id')::bigint;
    ticket uuid := current_setting('beam_case.case_id')::uuid;
    evidence text := current_setting('beam_case.evidence_sha256');
    decision text := current_setting('beam_case.decision');
    owner_role name;
    ledger_audit jsonb;
BEGIN
    IF current_setting('beam_case.database') IS DISTINCT FROM current_database()
        OR evidence !~ '^[0-9a-f]{64}$' OR decision NOT IN ('accepted','rejected')
        OR proof !~ '^[0-9]+:[0-9A-F]{64}$' OR claim !~ '^[0-9A-F]{64}$' OR target<=0
        OR current_setting('beam_case.ledger_review') <> 'all origins, balances and wallet batches reconciled' THEN
        RAISE EXCEPTION 'Invalid Beam reconciliation inputs; no decision recorded';
    END IF;
    IF NOT pg_try_advisory_xact_lock(1111834958,hashtext(pool))
        OR NOT pg_try_advisory_xact_lock(1111834957,hashtext(pool))
        OR NOT pg_try_advisory_xact_lock(1111834959,hashtext(pool)) THEN
        RAISE EXCEPTION 'Beam writer active; stop all origins and payout writers first';
    END IF;
    PERFORM ledger FROM miningcore_beam_control.ledgers
        WHERE ledger='public' AND claims='public.beam_proof_claims'::regclass FOR SHARE NOWAIT;
    IF NOT FOUND OR (SELECT count(DISTINCT v.oid) FROM pg_rewrite w
        JOIN pg_class v ON v.oid=w.ev_class AND v.relnamespace=pg_my_temp_schema()
        JOIN pg_depend d ON d.classid='pg_rewrite'::regclass AND d.objid=w.oid AND d.refclassid='pg_class'::regclass
        JOIN pg_class t ON t.oid=d.refobjid AND t.relname=v.relname AND t.relkind IN ('r','p')
        JOIN pg_class c ON c.oid='public.beam_proof_claims'::regclass AND t.relnamespace=c.relnamespace
        WHERE v.relname IN ('beam_proof_claims','blocks','shares','beam_journal_receipts'))<>4 THEN
        RAISE EXCEPTION 'Public claims table is not the registered Beam ledger; no repair attempted';
    END IF;
    IF to_regclass('miningcore_payout_control.batches') IS NOT NULL THEN
        IF EXISTS(SELECT FROM miningcore_payout_control.batches WHERE pool_id=pool AND completed IS NULL) THEN
            RAISE EXCEPTION 'Outstanding wallet batch: reconcile its outcome before resolving the proof';
        END IF;
    END IF;
    SELECT DISTINCT pg_get_userbyid(c.relowner) INTO STRICT owner_role FROM pg_rewrite w
        JOIN pg_depend d ON d.classid='pg_rewrite'::regclass AND d.objid=w.oid AND d.refclassid='pg_class'::regclass
        JOIN pg_class c ON c.oid=d.refobjid AND c.relkind IN ('r','p')
        WHERE w.ev_class='pg_temp.shares'::regclass;
    IF pg_has_role(owner_role,current_user,'MEMBER') OR EXISTS(SELECT FROM pg_roles WHERE
        (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls) AND pg_has_role(owner_role,oid,'MEMBER'))
        OR has_any_column_privilege(owner_role,'miningcore_beam_control.decisions','INSERT,UPDATE')
        OR has_table_privilege(owner_role,'miningcore_beam_control.decisions','DELETE,TRUNCATE,TRIGGER')
        OR has_schema_privilege(owner_role,'miningcore_beam_control','CREATE') THEN
        RAISE EXCEPTION 'Reconcile with an independent administrator and a restricted ledger owner';
    END IF;
    IF NOT EXISTS(SELECT FROM miningcore_beam_control.holds WHERE ledger='public' AND poolid=pool AND proofkey=proof AND claimkey=claim)
        OR EXISTS(SELECT FROM miningcore_beam_control.decisions WHERE ledger='public' AND poolid=pool AND proofkey=proof AND claimkey=claim) THEN
        RAISE EXCEPTION 'An open registered Beam hold is required';
    END IF;
    IF to_regclass('miningcore_beam_control.legacy_archive') IS NOT NULL THEN
        IF EXISTS(SELECT FROM miningcore_beam_control.legacy_archive a WHERE a.ledger='public'
            AND a.poolid=pool AND a.proofkey=proof AND a.claimkey=claim
            AND a.resolution<>CASE decision WHEN 'accepted' THEN 1 ELSE 2 END) THEN
            RAISE EXCEPTION 'Decision disagrees with independently reviewed historical verdict';
        END IF;
    END IF;
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON pg_temp.blocks, pg_temp.shares, pg_temp.beam_proof_claims, pg_temp.beam_journal_receipts TO %I',owner_role);
    EXECUTE format('ALTER FUNCTION pg_temp.beam_apply_ledger(text,text,text,bigint,text,text) OWNER TO %I',owner_role);
    ledger_audit := pg_temp.beam_apply_ledger(pool,proof,claim,target,decision,current_setting('beam_case.original_claim',true));
    IF NOT EXISTS(SELECT FROM miningcore_beam_control.ledgers
        WHERE ledger='public' AND claims=to_regclass('public.beam_proof_claims')) THEN
        RAISE EXCEPTION 'Registered Beam ledger changed during repair; no decision recorded';
    END IF;
    INSERT INTO miningcore_beam_control.decisions(ledger,poolid,proofkey,claimkey,resolution,resolutionaudit)
    VALUES('public',pool,proof,claim,CASE decision WHEN 'accepted' THEN 1 ELSE 2 END,
        ledger_audit || jsonb_build_object('case',ticket,'evidence_sha256',evidence,'decision',decision,'blockid',target,
            'actor',session_user,'at',clock_timestamp()));
END
$resolve$;
DROP FUNCTION pg_temp.beam_apply_ledger(text,text,text,bigint,text,text);
DROP VIEW pg_temp.beam_proof_claims, pg_temp.blocks, pg_temp.shares, pg_temp.beam_journal_receipts;
RELEASE SAVEPOINT beam_resolution;
