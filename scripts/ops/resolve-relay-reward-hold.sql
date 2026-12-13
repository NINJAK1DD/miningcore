-- Offline only. See docs/share-relays.md. Run with psql -X -1 -v ON_ERROR_STOP=1.
-- No funds move here. The original observation and approval remain on an
-- internal, terminal record. A restored SOLO proof still needs classification.
SAVEPOINT relay_review;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
SET LOCAL extra_float_digits = 3;
SET LOCAL lock_timeout = '5s';
CREATE TEMP TABLE relay_review_input ON COMMIT DROP AS
    SELECT :'review'::text AS document, :'approved_sha256'::text AS digest;

-- Apply the same strict parser and ledger identity checks to new approvals
-- and every archived document. No persistent functions or grants.
CREATE FUNCTION pg_temp.parse_relay_review(document text, digest text)
RETURNS jsonb LANGUAGE plpgsql AS $parse$
DECLARE
    review jsonb;
    fields text[];
BEGIN
    IF document IS NULL OR digest IS NULL THEN
        RAISE EXCEPTION 'Missing relay approval document or digest; reconcile historical evidence';
    END IF;
    IF encode(sha256(convert_to(document,'UTF8')), 'hex') IS DISTINCT FROM digest THEN
        RAISE EXCEPTION 'Relay review digest does not match approval';
    END IF;
    -- jsonb collapses repeated keys. Inspect the raw JSON first (including
    -- nested objects); json_each unescapes keys even on PostgreSQL 15.
    IF document ~ '[\r\n]' OR json_typeof(document::json) <> 'object'
        OR EXISTS (
            WITH RECURSIVE objects(doc) AS (
                SELECT document::json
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
    review := document::jsonb;
    fields := ARRAY['database','system','database_oid','blocks_oid','approved_by','reason',
        'evidence_sha256','inventory','decision'];
    CASE review->>'decision'
        WHEN 'restore-solo' THEN
            fields := fields || ARRAY['policy','coinbase_txid','received_utc'];
            IF NOT coalesce(review->>'received_utc' ~
                '^[0-9]{4}-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,6})?Z$',false) THEN
                RAISE EXCEPTION 'Expected original UTC receipt YYYY-MM-DDTHH:MM:SS[.ffffff]Z';
            END IF;
            PERFORM (review->>'received_utc')::timestamptz;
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

    RETURN review;
END
$parse$;

DO $resolve$
DECLARE
    input pg_temp.relay_review_input%ROWTYPE;
    review jsonb;
    hold public.blocks%ROWTYPE;
    survivor public.blocks%ROWTYPE;
    candidate bigint;
    terms text;
    proof text;
    received timestamptz;
    archived jsonb;
    original jsonb;
    previous jsonb := '{}';
    observation public.blocks%ROWTYPE;
    audit jsonb;
BEGIN
    SELECT * INTO STRICT input FROM pg_temp.relay_review_input;
    review := pg_temp.parse_relay_review(input.document, input.digest);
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
        ORDER BY id
    LOOP
        IF observation.status='orphaned' AND observation.type='relay-reward-hold'
            AND starts_with(observation.transactionconfirmationdata,'relay-resolved:') THEN
            audit := substr(observation.transactionconfirmationdata,length('relay-resolved:')+1)::jsonb;
            archived := pg_temp.parse_relay_review(audit->>'document', audit->>'approved_sha256');
            original := archived->'original';
            -- Only these three fields change at resolution. Nullable merged
            -- evidence columns may have been added since the original approval.
            IF NOT coalesce(jsonb_typeof(audit->'document')='string'
                AND archived=audit->'review'
                AND review->'prior_resolutions'->(observation.id::text)=audit->'approved_sha256'
                AND coalesce(archived->'prior_resolutions','{}'::jsonb)=previous
                AND original->>'status'='quarantined'
                AND (original->'type'='null'::jsonb OR original->>'type'='relay-reward-hold')
                AND original->>'transactionconfirmationdata' ~ '^merged-conflict:relay-terms:[0-9a-f]{64}$'
                AND jsonb_strip_nulls(original - ARRAY['status','type','transactionconfirmationdata']) =
                    jsonb_strip_nulls(to_jsonb(observation) - ARRAY['status','type','transactionconfirmationdata'])
                AND observation.blockheight=hold.blockheight AND lower(observation.hash)=lower(hold.hash)
                AND observation.miner IS NOT DISTINCT FROM hold.miner
                AND ((review->>'decision'='no-entitlement' AND archived->>'decision'='no-entitlement'
                        AND audit->'candidate_id'='null'::jsonb)
                    OR (review->>'decision'='duplicate' AND archived->>'decision' IN ('duplicate','restore-solo')
                        AND audit->'candidate_id'=review->'candidate_id'
                        AND (archived->>'decision'<>'duplicate' OR archived->'candidate_id'=audit->'candidate_id')
                        AND archived->>'policy'=review->>'policy'
                        AND archived->>'coinbase_txid'=review->>'coinbase_txid')),false) THEN
                RAISE EXCEPTION 'Conflicting prior relay resolution; historical reconciliation required';
            END IF;
            -- Pending -> confirmed may change classification and reward,
            -- never the restored receipt boundary or original work.
            IF archived->>'decision'='restore-solo' AND NOT EXISTS (
                SELECT FROM public.blocks b WHERE b.id=(review->>'candidate_id')::bigint
                    AND b.created=(archived->>'received_utc')::timestamptz
                    AND float8send(b.networkdifficulty)=float8send(observation.networkdifficulty)
                    AND b.type='block') THEN
                RAISE EXCEPTION 'Restored SOLO candidate no longer matches approved receipt time or work';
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
        received := (review->>'received_utc')::timestamptz;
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
        SELECT b.* INTO STRICT survivor FROM public.blocks b
        WHERE id=(review->>'candidate_id')::bigint AND poolid=hold.poolid AND id<>hold.id
            AND blockheight=hold.blockheight AND lower(hash)=lower(hold.hash) AND miner=hold.miner
            AND hold.hash ~ '^[0-9a-fA-F]{64}$' AND length(btrim(hold.miner))>0
            AND (type IS NULL OR type='block') AND status IN ('pending','confirmed')
            AND to_jsonb(b)->>'winningaccountingid' IS NULL AND to_jsonb(b)->>'mergedsoloentitlement' IS NULL
            AND settlementmode IS NULL AND ordinaryrewardpolicy=review->>'policy'
            AND ordinaryrewardpolicy ~ '^ordinary-v2:SOLO:[0-9A-F]{64}$'
            AND transactionconfirmationdata=review->>'coinbase_txid'
            AND transactionconfirmationdata ~ '^[0-9a-fA-F]{64}$';
        -- Pending work still awaits classification. Never use a damaged
        -- confirmed row as evidence to release a wallet hold (NaN sorts
        -- above infinity in PostgreSQL).
        IF survivor.status='confirmed' AND NOT coalesce(
            survivor.reward > 0 AND survivor.reward < 'Infinity'::numeric
            AND survivor.confirmationprogress = 1, false) THEN
            RAISE EXCEPTION 'Confirmed candidate requires a finite positive reward and complete confirmation progress; historical reconciliation required';
        END IF;
        candidate := survivor.id;
    END IF;

    UPDATE public.blocks SET type='relay-reward-hold', status='orphaned',
        transactionconfirmationdata='relay-resolved:' || jsonb_build_object(
            'review',review, 'document',input.document, 'approved_sha256',input.digest, 'operator',session_user,
            'resolved_utc',clock_timestamp(), 'candidate_id',candidate)::text
    WHERE id=hold.id;
END
$resolve$;
DROP FUNCTION pg_temp.parse_relay_review(text,text);
RELEASE SAVEPOINT relay_review;
