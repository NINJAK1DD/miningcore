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
BEGIN
    IF current_setting('beam_case.database') IS DISTINCT FROM current_database()
        OR evidence !~ '^[0-9a-f]{64}$' OR decision NOT IN ('accepted','rejected')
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
    SELECT b.status,b.transactionconfirmationdata INTO STRICT old_status,old_marker
    FROM public.beam_proof_claims c JOIN public.blocks b ON b.poolid=c.poolid AND b.id=c.blockid
    WHERE c.poolid=pool AND c.proofkey=proof AND c.claimkey=claim AND b.id=target
        AND c.outcomes=3 AND c.resolution IS NULL
        AND (b.status='confirmed' OR (b.status='quarantined' AND b.type='beam-submission-uncertain'))
        AND NOT EXISTS(SELECT FROM public.beam_proof_claims rival WHERE rival.poolid=pool
            AND rival.proofkey=proof AND rival.claimkey<>claim)
    FOR UPDATE OF b,c;
    IF old_status <> 'confirmed' THEN
        UPDATE public.blocks SET status=CASE decision WHEN 'accepted' THEN 'pending' ELSE 'orphaned' END,
            reward=0, transactionconfirmationdata=regexp_replace(old_marker,'^beam-ready-v1:','beam-late-credit-v1:')
        WHERE id=target;
    END IF;
    UPDATE public.beam_proof_claims SET resolution=CASE decision WHEN 'accepted' THEN 1 ELSE 2 END,
        resolutionaudit=jsonb_build_object('case',ticket,'evidence_sha256',evidence,'decision',decision,
            'previous_status',old_status,'previous_marker',old_marker,'actor',session_user,'at',clock_timestamp())
    WHERE poolid=pool AND proofkey=proof AND claimkey=claim;
    -- Release only an inbox entry whose original was materialized and whose
    -- definitive observations are retained. Never consume a different claim.
    DELETE FROM public.beam_journal_receipts WHERE poolid=pool AND proofkey=proof AND claimkey=claim
        AND observed IS NOT NULL AND accepted IS NOT NULL AND NOT outcomepending;
END
$resolve$;
