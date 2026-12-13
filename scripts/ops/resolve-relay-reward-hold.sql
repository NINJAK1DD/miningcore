-- Offline only. See docs/share-relays.md. Run with psql -X -1 -v ON_ERROR_STOP=1.
-- No funds move here. The original observation and approval remain on an
-- internal, terminal record. A restored SOLO proof still needs classification.
SAVEPOINT relay_review;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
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
    fields text[];
    previous jsonb := '{}';
    observation public.blocks%ROWTYPE;
    audit jsonb;
BEGIN
    SELECT * INTO STRICT input FROM pg_temp.relay_review_input;
    IF encode(sha256(convert_to(input.document,'UTF8')), 'hex') IS DISTINCT FROM input.digest THEN
        RAISE EXCEPTION 'Relay review digest does not match approval';
    END IF;
    -- jsonb collapses repeated keys. Inspect the raw JSON first (including
    -- nested objects); json_each unescapes keys even on PostgreSQL 15.
    IF input.document ~ '[\r\n]' OR json_typeof(input.document::json) <> 'object'
        OR EXISTS (
            WITH RECURSIVE objects(doc) AS (
                SELECT input.document::json
                UNION ALL
                SELECT value FROM objects CROSS JOIN LATERAL json_each(doc)
                WHERE json_typeof(value)='object'
            )
            SELECT FROM objects WHERE EXISTS (
                SELECT FROM json_each(doc) GROUP BY key
                HAVING count(*)>1 OR bool_or(json_typeof(value)='array'))
        ) THEN
        RAISE EXCEPTION 'Expected one JSON object without duplicate keys, arrays or line breaks';
    END IF;
    review := input.document::jsonb;
    fields := ARRAY['database','system','database_oid','blocks_oid','approved_by','reason',
        'evidence_sha256','inventory','decision'];
    CASE review->>'decision'
        WHEN 'restore-solo' THEN
            fields := fields || ARRAY['policy','coinbase_txid','received_utc'];
            IF NOT coalesce(review->>'received_utc' ~
                '^[0-9]{4}-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,6})?Z$',false) THEN
                RAISE EXCEPTION 'Expected original UTC receipt YYYY-MM-DDTHH:MM:SS[.ffffff]Z';
            END IF;
            received := (review->>'received_utc')::timestamptz;
        WHEN 'duplicate' THEN
            fields := fields || ARRAY['policy','coinbase_txid'];
            IF NOT coalesce(jsonb_typeof(review->'candidate_id')='number'
                AND review->>'candidate_id' ~ '^[1-9][0-9]*$',false) THEN
                RAISE EXCEPTION 'Expected a positive numeric candidate_id';
            END IF;
        WHEN 'no-entitlement' THEN NULL;
        ELSE RAISE EXCEPTION 'Unsupported relay decision';
    END CASE;
    IF EXISTS (SELECT FROM unnest(fields) AS f
            WHERE jsonb_typeof(review->f) IS DISTINCT FROM 'string' OR review->>f !~ '[^[:space:]]')
        OR jsonb_typeof(review->'original') IS DISTINCT FROM 'object'
        OR (review - fields - 'original' - 'prior_resolutions') IS DISTINCT FROM
            (CASE WHEN review->>'decision'='duplicate' THEN jsonb_build_object('candidate_id',review->'candidate_id')
                  ELSE '{}'::jsonb END) THEN
        RAISE EXCEPTION 'Missing, unexpected or incorrectly typed approval fields for relay decision';
    END IF;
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
    IF to_regclass('public.payout_manager_ownership') IS NULL OR
        to_regclass('miningcore_payout_control.state') IS NULL OR
        to_regclass('miningcore_payout_control.batches') IS NULL THEN
        RAISE EXCEPTION 'Requires original public ledger with wallet control v2; otherwise use historical reconciliation';
    END IF;
    LOCK TABLE public.payout_manager_ownership, miningcore_payout_control.state,
        miningcore_payout_control.batches, public.blocks IN SHARE ROW EXCLUSIVE MODE;
    IF NOT EXISTS (SELECT FROM public.payout_manager_ownership WHERE id=1 AND owner_id IS NULL)
        OR NOT EXISTS (SELECT FROM miningcore_payout_control.state WHERE id=1 AND paused AND protocol_version=2)
        OR EXISTS (SELECT FROM miningcore_payout_control.batches WHERE completed IS NULL) THEN
        RAISE EXCEPTION 'Stop all writers, pause payouts and reconcile outstanding batches first';
    END IF;
    -- Ordinary upgrades need neither merged migration. Present columns must
    -- match the supported nullable, no-default financial schema.
    IF 'public.blocks'::regclass::oid::text <> review->>'blocks_oid' OR EXISTS (
        SELECT FROM (VALUES ('ordinaryrewardpolicy','text'::regtype),
            ('winningaccountingid','uuid'::regtype), ('mergedsoloentitlement','boolean'::regtype)) AS expected(col,typ)
        LEFT JOIN pg_attribute a ON attrelid='public.blocks'::regclass AND attname=col AND NOT attisdropped
        WHERE (attnum IS NULL AND col='ordinaryrewardpolicy')
            OR atttypid<>typ OR attnotnull OR atthasdef) THEN
        RAISE EXCEPTION 'Wrong blocks table or incompatible reward-policy / merged evidence columns';
    END IF;
    SELECT * INTO STRICT hold FROM public.blocks WHERE id=(review->'original'->>'id')::bigint FOR UPDATE;
    IF NOT coalesce(to_jsonb(hold) = review->'original'
        AND hold.status='quarantined' AND (hold.type IS NULL OR hold.type='relay-reward-hold')
        AND hold.transactionconfirmationdata ~ '^merged-conflict:relay-terms:[0-9a-f]{64}$'
        AND hold.ordinaryrewardpolicy IS NULL AND hold.settlementmode IS NULL
        AND hold.reward IS NULL AND hold.confirmationprogress=0
        AND to_jsonb(hold)->>'winningaccountingid' IS NULL AND hold.effort IS NULL AND hold.minereffort IS NULL
        AND to_jsonb(hold)->>'mergedsoloentitlement' IS NULL, false) THEN
        RAISE EXCEPTION 'Not the reviewed, unallocated relay marker';
    END IF;

    -- Only a consistent repetition can use a prior audit. A paid/restored
    -- candidate must still exist and match the duplicate query below.
    FOR observation IN SELECT * FROM public.blocks WHERE poolid=hold.poolid AND id<>hold.id
        AND (blockheight=hold.blockheight OR lower(hash)=lower(hold.hash)
            OR lower(transactionconfirmationdata)=lower(review->>'coinbase_txid'))
    LOOP
        IF observation.status='orphaned' AND observation.type='relay-reward-hold'
            AND starts_with(observation.transactionconfirmationdata,'relay-resolved:') THEN
            audit := substr(observation.transactionconfirmationdata,length('relay-resolved:')+1)::jsonb;
            IF NOT coalesce(observation.blockheight=hold.blockheight AND lower(observation.hash)=lower(hold.hash)
                AND observation.miner IS NOT DISTINCT FROM hold.miner
                AND audit->>'approved_sha256' ~ '^[0-9a-f]{64}$'
                AND (audit->'review'->'original'->>'id')::bigint=observation.id
                AND ((review->>'decision'='no-entitlement' AND audit->'review'->>'decision'='no-entitlement'
                        AND audit->'candidate_id'='null'::jsonb)
                    OR (review->>'decision'='duplicate' AND audit->'review'->>'decision' IN ('duplicate','restore-solo')
                        AND audit->'candidate_id'=review->'candidate_id'
                        AND audit->'review'->>'policy'=review->>'policy'
                        AND audit->'review'->>'coinbase_txid'=review->>'coinbase_txid')),false) THEN
                RAISE EXCEPTION 'Conflicting prior relay resolution; historical reconciliation required';
            END IF;
            previous := previous || jsonb_build_object(observation.id::text,audit->>'approved_sha256');
        ELSIF review->>'decision'<>'duplicate' OR observation.id::text<>review->>'candidate_id' THEN
            RAISE EXCEPTION 'Existing block observation requires duplicate or historical reconciliation';
        END IF;
    END LOOP;
    IF coalesce(review->'prior_resolutions','{}'::jsonb) IS DISTINCT FROM previous THEN
        RAISE EXCEPTION 'Reconcile and approve the complete prior_resolutions history';
    END IF;

    IF review->>'decision' = 'restore-solo' THEN
        terms := review->>'policy';
        proof := review->>'coinbase_txid';
        IF NOT coalesce(terms ~ '^ordinary-v2:SOLO:[0-9A-F]{64}$'
            AND proof ~ '^[0-9a-fA-F]{64}$' AND hold.hash ~ '^[0-9a-fA-F]{64}$'
            AND length(btrim(hold.miner))>0 AND hold.blockheight>0
            AND hold.networkdifficulty>0 AND hold.networkdifficulty<'Infinity'::float8
            AND received >= '2009-01-03' AND received<=hold.created, false) THEN
            RAISE EXCEPTION 'Invalid or already recorded SOLO winner; do not duplicate or guess credit';
        END IF;
        INSERT INTO public.blocks(poolid, blockheight, networkdifficulty, status, type,
            transactionconfirmationdata, miner, hash, created, ordinaryrewardpolicy)
        VALUES(hold.poolid, hold.blockheight, hold.networkdifficulty, 'pending', 'block',
            proof, hold.miner, hold.hash, received, terms) RETURNING id INTO candidate;
    ELSIF review->>'decision' = 'duplicate' THEN
        SELECT id INTO STRICT candidate FROM public.blocks b
        WHERE id=(review->>'candidate_id')::bigint AND poolid=hold.poolid AND id<>hold.id
            AND blockheight=hold.blockheight AND lower(hash)=lower(hold.hash) AND miner=hold.miner
            AND hold.hash ~ '^[0-9a-fA-F]{64}$' AND length(btrim(hold.miner))>0
            AND (type IS NULL OR type='block') AND status IN ('pending','confirmed')
            AND to_jsonb(b)->>'winningaccountingid' IS NULL AND to_jsonb(b)->>'mergedsoloentitlement' IS NULL
            AND settlementmode IS NULL AND ordinaryrewardpolicy=review->>'policy'
            AND ordinaryrewardpolicy ~ '^ordinary-v2:SOLO:[0-9A-F]{64}$'
            AND transactionconfirmationdata=review->>'coinbase_txid'
            AND transactionconfirmationdata ~ '^[0-9a-fA-F]{64}$';
    END IF;

    UPDATE public.blocks SET type='relay-reward-hold', status='orphaned',
        transactionconfirmationdata='relay-resolved:' || jsonb_build_object(
            'review',review, 'document',input.document, 'approved_sha256',input.digest, 'operator',session_user,
            'resolved_utc',clock_timestamp(), 'candidate_id',candidate)::text
    WHERE id=hold.id;
END
$resolve$;
RELEASE SAVEPOINT relay_review;
