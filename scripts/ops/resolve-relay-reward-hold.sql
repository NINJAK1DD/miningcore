-- Offline only. See docs/share-relays.md. Run with psql -X -1 -v ON_ERROR_STOP=1.
-- No funds move here. The original observation and approval remain on an
-- internal, terminal record. A restored SOLO proof still needs classification.
SAVEPOINT relay_review;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL lock_timeout = '5s';
CREATE TEMP TABLE relay_review_input ON COMMIT DROP AS
    SELECT :'review'::text AS document, :'approved_sha256'::text AS digest;

DO $resolve$
DECLARE
    input pg_temp.relay_review_input%ROWTYPE;
    review jsonb;
    hold public.blocks%ROWTYPE;
    candidate bigint;
    terms text;
    proof text;
    received timestamptz;
BEGIN
    SELECT * INTO STRICT input FROM pg_temp.relay_review_input;
    IF encode(sha256(convert_to(input.document,'UTF8')), 'hex') IS DISTINCT FROM input.digest THEN
        RAISE EXCEPTION 'Relay review digest does not match approval';
    END IF;
    review := input.document::jsonb;
    IF NOT coalesce(review->>'database' = current_database()
        AND review->>'system' = (SELECT system_identifier::text FROM pg_control_system())
        AND review->>'database_oid' = (SELECT oid::text FROM pg_database WHERE datname=current_database())
        AND review->>'blocks_oid' = 'public.blocks'::regclass::oid::text
        AND review->>'evidence_sha256' ~ '^[0-9a-f]{64}$'
        AND review->>'inventory' = 'all endpoints reconciled'
        AND length(btrim(review->>'approved_by')) BETWEEN 1 AND 128
        AND length(btrim(review->>'reason')) BETWEEN 1 AND 1024, false) THEN
        RAISE EXCEPTION 'Missing approval, incomplete evidence inventory or wrong ledger';
    END IF;

    IF NOT pg_try_advisory_xact_lock(19779,5259609) THEN
        RAISE EXCEPTION 'Stop the payout manager before resolving a relay hold';
    END IF;
    LOCK TABLE public.payout_manager_ownership, miningcore_payout_control.state,
        miningcore_payout_control.batches, public.blocks IN SHARE ROW EXCLUSIVE MODE;
    IF EXISTS (SELECT FROM public.payout_manager_ownership WHERE owner_id IS NOT NULL)
        OR NOT EXISTS (SELECT FROM miningcore_payout_control.state WHERE paused AND protocol_version=2)
        OR EXISTS (SELECT FROM miningcore_payout_control.batches WHERE completed IS NULL) THEN
        RAISE EXCEPTION 'Stop all writers, pause payouts and reconcile outstanding batches first';
    END IF;
    SELECT * INTO STRICT hold FROM public.blocks WHERE id=(review->'original'->>'id')::bigint FOR UPDATE;
    IF NOT coalesce(to_jsonb(hold) = review->'original'
        AND hold.status='quarantined' AND (hold.type IS NULL OR hold.type='relay-reward-hold')
        AND hold.transactionconfirmationdata ~ '^merged-conflict:relay-terms:[0-9a-f]{64}$'
        AND hold.ordinaryrewardpolicy IS NULL AND hold.settlementmode IS NULL
        AND hold.reward IS NULL AND hold.confirmationprogress=0
        AND hold.winningaccountingid IS NULL AND hold.effort IS NULL AND hold.minereffort IS NULL
        AND hold.mergedsoloentitlement IS NULL, false) THEN
        RAISE EXCEPTION 'Not the reviewed, unallocated relay marker';
    END IF;

    IF review->>'decision' = 'restore-solo' THEN
        terms := review->>'policy';
        proof := review->>'coinbase_txid';
        received := (review->>'received_utc')::timestamptz;
        IF NOT coalesce(terms ~ '^ordinary-v2:SOLO:[0-9A-F]{64}$'
            AND proof ~ '^[0-9a-fA-F]{64}$' AND hold.hash ~ '^[0-9a-fA-F]{64}$'
            AND length(btrim(hold.miner))>0 AND hold.blockheight>0
            AND hold.networkdifficulty>0 AND hold.networkdifficulty<'Infinity'::float8
            AND received >= '2009-01-03' AND received<=hold.created, false)
            OR EXISTS (SELECT FROM public.blocks WHERE poolid=hold.poolid AND id<>hold.id
                AND (blockheight=hold.blockheight OR lower(hash)=lower(hold.hash)
                    OR lower(transactionconfirmationdata)=lower(proof))) THEN
            RAISE EXCEPTION 'Invalid or already recorded SOLO winner; do not duplicate or guess credit';
        END IF;
        INSERT INTO public.blocks(poolid, blockheight, networkdifficulty, status, type,
            transactionconfirmationdata, miner, hash, created, ordinaryrewardpolicy)
        VALUES(hold.poolid, hold.blockheight, hold.networkdifficulty, 'pending', 'block',
            proof, hold.miner, hold.hash, received, terms) RETURNING id INTO candidate;
    ELSIF review->>'decision' = 'duplicate' THEN
        SELECT id INTO STRICT candidate FROM public.blocks
        WHERE id=(review->>'candidate_id')::bigint AND poolid=hold.poolid AND id<>hold.id
            AND blockheight=hold.blockheight AND lower(hash)=lower(hold.hash) AND miner=hold.miner
            AND hold.hash ~ '^[0-9a-fA-F]{64}$' AND length(btrim(hold.miner))>0
            AND (type IS NULL OR type='block') AND status IN ('pending','confirmed')
            AND settlementmode IS NULL AND ordinaryrewardpolicy=review->>'policy'
            AND ordinaryrewardpolicy ~ '^ordinary-v2:SOLO:[0-9A-F]{64}$'
            AND transactionconfirmationdata=review->>'coinbase_txid'
            AND transactionconfirmationdata ~ '^[0-9a-fA-F]{64}$';
    ELSIF review->>'decision' = 'no-entitlement' THEN
        IF EXISTS (SELECT FROM public.blocks WHERE poolid=hold.poolid AND id<>hold.id
            AND (blockheight=hold.blockheight OR lower(hash)=lower(hold.hash))) THEN
            RAISE EXCEPTION 'Existing observation requires duplicate or historical reconciliation';
        END IF;
    ELSE
        RAISE EXCEPTION 'Unsupported relay decision';
    END IF;

    UPDATE public.blocks SET type='relay-reward-hold', status='orphaned',
        transactionconfirmationdata='relay-resolved:' || jsonb_build_object(
            'review',review, 'approved_sha256',input.digest, 'operator',session_user,
            'resolved_utc',clock_timestamp(), 'candidate_id',candidate)::text
    WHERE id=hold.id;
END
$resolve$;
RELEASE SAVEPOINT relay_review;
