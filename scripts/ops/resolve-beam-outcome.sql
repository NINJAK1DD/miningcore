-- Run inside the stopped-writer reconciliation procedure in docs/database.md.
-- One atomic decision; retain the original mask, even after a later replay.
DO $resolve$
DECLARE
    pool text := current_setting('beam_case.pool');
    proof text := current_setting('beam_case.proof');
    claim text := current_setting('beam_case.claim');
    target bigint := current_setting('beam_case.block_id')::bigint;
    ticket uuid := current_setting('beam_case.case_id')::uuid;
    evidence text := current_setting('beam_case.evidence_sha256');
    decision text := current_setting('beam_case.decision');
    old_status text;
    old_marker text;
    withheld double precision;
    posted boolean;
    original text;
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
    IF to_regclass('miningcore_payout_control.batches') IS NOT NULL THEN
        IF EXISTS(SELECT FROM miningcore_payout_control.batches WHERE pool_id=pool AND completed IS NULL) THEN
            RAISE EXCEPTION 'Outstanding wallet batch: reconcile its outcome before resolving the proof';
        END IF;
    END IF;
    IF EXISTS(SELECT FROM public.beam_journal_receipts j WHERE j.poolid=pool
        AND (j.proofkey IS NULL OR (j.proofkey=proof AND j.claimkey IS DISTINCT FROM claim)))
        OR EXISTS(SELECT FROM public.beam_proof_claims c WHERE c.poolid=pool AND c.proofkey=proof AND c.claimkey<>claim) THEN
        RAISE EXCEPTION 'Unresolved or competing claim: preserve the inbox and wallet hold';
    END IF;
    -- Older claims may lack the block id. A canonical public hash, height,
    -- operator-supplied id or matching finder alone is never a proof binding.
    IF EXISTS(SELECT FROM public.beam_proof_claims WHERE poolid=pool AND proofkey=proof AND claimkey=claim AND blockid IS NULL) THEN
    original := current_setting('beam_case.original_claim',true);
    IF upper(encode(sha256(convert_to(original,'UTF8')),'hex')) IS DISTINCT FROM claim
       OR jsonb_array_length(original::jsonb)<>5 THEN
        RAISE EXCEPTION 'Historical binding requires the exact original attribution matching the claim digest';
    END IF;
    UPDATE public.beam_proof_claims SET blockid=target
    WHERE poolid=pool AND proofkey=proof AND claimkey=claim AND blockid IS NULL AND outcomes=3
        AND target=(SELECT min(b.id) FROM public.blocks b
            WHERE b.poolid=pool AND starts_with(proof,b.blockheight::text||':')
                AND b.miner IS NOT DISTINCT FROM (original::jsonb->>0)
                AND b.source IS NOT DISTINCT FROM (original::jsonb->>1)
                AND extract(epoch FROM b.created)*1000000+62135596800000000=(original::jsonb->>2)::numeric
                AND b.networkdifficulty=(original::jsonb->>3)::double precision
                AND regexp_replace(b.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:')=(original::jsonb->>4)
                AND CASE WHEN b.hash ~ '^[0-9A-Fa-f]+$' AND length(b.hash)%2=0 THEN
                    proof=b.blockheight::text||':'||upper(encode(sha256(decode(b.hash,'hex')),'hex')) ELSE false END
            HAVING count(*)=1);
    END IF;
    SELECT b.status,b.transactionconfirmationdata,c.withheldweight,c.ordinaryposted INTO STRICT old_status,old_marker,withheld,posted
    FROM public.beam_proof_claims c JOIN public.blocks b ON b.poolid=c.poolid AND b.id=c.blockid
    WHERE c.poolid=pool AND c.proofkey=proof AND c.claimkey=claim AND b.id=target
        AND c.outcomes=3
        AND (b.status='confirmed' OR (b.status IN ('pending','quarantined') AND b.type='beam-submission-uncertain'))
    FOR UPDATE OF b,c;
    IF starts_with(old_marker,'beam-accepted-v1:') AND posted IS NULL AND NOT EXISTS(
        SELECT FROM public.shares WHERE poolid=pool AND beamproof=proof) THEN
        RAISE EXCEPTION 'No durable ordinary credit history: reconcile historical posting before releasing the hold';
    END IF;
    IF (posted IS FALSE)<>(withheld IS NOT NULL) THEN
        RAISE EXCEPTION 'Inconsistent ordinary credit history';
    END IF;
    IF withheld IS NOT NULL THEN
        IF NOT starts_with(old_marker,'beam-accepted-v1:') OR EXISTS(
            SELECT FROM public.shares WHERE poolid=pool AND beamproof=proof) THEN
            RAISE EXCEPTION 'Withheld ordinary credit conflicts with the share ledger';
        END IF;
        -- Restore only credit known never to have been posted. A rejected
        -- block still earned this ordinary share. Absence from shares is not evidence.
        INSERT INTO public.shares(poolid,blockheight,miner,difficulty,networkdifficulty,source,created,ipaddress,beamproof)
        SELECT poolid,blockheight,miner,withheld,networkdifficulty,source,created,'',proof FROM public.blocks WHERE id=target;
        UPDATE public.beam_proof_claims SET withheldweight=NULL,ordinaryposted=true WHERE poolid=pool AND proofkey=proof AND claimkey=claim;
    ELSIF decision='rejected' AND starts_with(old_marker,'beam-released-v1:') THEN
        -- Do not reverse past balances; exclude this deferred weight from future reward windows.
        DELETE FROM public.shares WHERE poolid=pool AND beamproof=proof;
    END IF;
    IF old_status <> 'confirmed' THEN
        UPDATE public.blocks SET status=CASE decision WHEN 'accepted' THEN 'pending' ELSE 'orphaned' END,
            type=CASE WHEN decision='accepted' AND starts_with(old_marker,'beam-accepted-v1:') THEN NULL ELSE type END,
            reward=0, transactionconfirmationdata=regexp_replace(old_marker,'^beam-ready-v1:','beam-late-credit-v1:')
        WHERE id=target;
    END IF;
    -- The primary key refuses a second decision and rolls back all side effects.
    INSERT INTO miningcore_beam_control.decisions(ledger,poolid,proofkey,claimkey,resolution,resolutionaudit)
    VALUES('public',pool,proof,claim,CASE decision WHEN 'accepted' THEN 1 ELSE 2 END,
        jsonb_build_object('case',ticket,'evidence_sha256',evidence,'decision',decision,'blockid',target,
            'previous_status',old_status,'previous_marker',old_marker,'restored_weight',withheld,'actor',session_user,'at',clock_timestamp()));
    -- Release only an inbox entry whose original was materialized and whose
    -- definitive observations are retained. Never consume a different claim.
    DELETE FROM public.beam_journal_receipts WHERE poolid=pool AND proofkey=proof AND claimkey=claim
        AND observed IS NOT NULL AND accepted IS NOT NULL AND NOT outcomepending
        AND materializedminer=(SELECT miner FROM public.blocks WHERE id=target);
END
$resolve$;
