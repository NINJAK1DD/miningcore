-- Stopped writers, standard public ledger, one restricted shares-owner transaction.
-- Reconstruct only the missing identifier: never change credit or authorize a payout.
SAVEPOINT beam_binding;
SET LOCAL search_path=pg_catalog,pg_temp;
DO $bind$
DECLARE
    pool text:=current_setting('beam_case.pool'); proof text:=current_setting('beam_case.proof');
    claim text:=current_setting('beam_case.claim'); original text:=current_setting('beam_case.original_claim');
    rawproof text:=lower(current_setting('beam_case.proof_hex')); target bigint:=current_setting('beam_case.block_id')::bigint;
    fields jsonb:=original::jsonb; matched bigint; supersession jsonb;
    duplicate_id bigint:=nullif(current_setting('beam_case.duplicate_block_id',true),'')::bigint;
    weight_text text:=current_setting('beam_case.weight_text',true);
BEGIN
    IF current_user<>(SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid='public.shares'::regclass)
        OR (SELECT rolsuper FROM pg_roles WHERE rolname=current_user)
        OR current_setting('beam_case.database')<>current_database()
        OR rawproof !~ '^[0-9a-f]{224}$' OR jsonb_array_length(fields)<>5
        OR upper(encode(sha256(convert_to(original,'UTF8')),'hex')) IS DISTINCT FROM claim THEN
        RAISE EXCEPTION 'Invalid restricted owner or original Beam attribution';
    END IF;
    IF starts_with(fields->>4,'beam-accepted-v1:') AND (weight_text IS NULL OR
        weight_text !~ '^[0-9]+([.][0-9]+)?([Ee][+-]?[0-9]+)?$' OR
        fields->>4 IS DISTINCT FROM 'beam-accepted-v1:'||upper(encode(sha256(convert_to(rawproof||':beam-late-credit-v1:'||weight_text,'UTF8')),'hex'))) THEN
        RAISE EXCEPTION 'Ordinary Beam binding requires the original committed weight_text';
    END IF;
    LOCK TABLE public.blocks, public.beam_proof_claims, public.beam_journal_receipts IN SHARE ROW EXCLUSIVE MODE NOWAIT;
    SELECT b.id INTO STRICT matched FROM public.blocks b WHERE b.poolid=pool AND b.id=target
        AND proof=b.blockheight::text||':'||upper(encode(sha256(decode(rawproof,'hex')),'hex'))
        AND (b.miner,b.source,extract(epoch FROM b.created)*1000000+62135596800000000,b.networkdifficulty)
            IS NOT DISTINCT FROM (fields->>0,fields->>1,(fields->>2)::numeric,(fields->>3)::float8)
        AND ((lower(b.hash)=rawproof AND regexp_replace(b.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:')=fields->>4)
          OR (b.status='confirmed' AND b.hash ~ '^[0-9A-Fa-f]{64}$' AND starts_with(fields->>4,'beam-late-credit-v1:') AND
            b.transactionconfirmationdata='beam-released-v1:'||upper(encode(sha256(convert_to(rawproof||':'||(fields->>4),'UTF8')),'hex')))
          OR (b.status='confirmed' AND b.hash ~ '^[0-9A-Fa-f]{64}$' AND b.transactionconfirmationdata=fields->>4 AND b.transactionconfirmationdata=
            'beam-accepted-v1:'||upper(encode(sha256(convert_to(rawproof||':beam-late-credit-v1:'||weight_text,'UTF8')),'hex'))));
    ALTER TABLE public.beam_proof_claims ADD COLUMN IF NOT EXISTS blockid bigint;
    ALTER TABLE public.beam_proof_claims ADD COLUMN IF NOT EXISTS legacyproof text,
        ADD COLUMN IF NOT EXISTS legacyoriginal text, ADD COLUMN IF NOT EXISTS legacyweighttext text,
        ADD COLUMN IF NOT EXISTS legacysupersession jsonb;
    -- Preserve the raw orphan, and record the old locator rather than deleting
    -- evidence to make the confirmed commitment the binding. No money moves.
    SELECT jsonb_build_object('previous',s.id,'canonical',b.id,'actor',session_user,'at',clock_timestamp())
        INTO supersession FROM public.beam_proof_claims c JOIN public.blocks s
          ON s.id=coalesce(duplicate_id,(c.legacysupersession->>'previous')::bigint,c.blockid)
        JOIN public.blocks b ON b.id=matched AND b.id<>s.id
        WHERE (c.poolid,c.proofkey,c.claimkey)=(pool,proof,claim)
          AND (c.legacysupersession IS NULL OR (c.legacysupersession->'previous'=to_jsonb(s.id)
            AND c.legacysupersession->'canonical'=to_jsonb(b.id)))
          AND (c.blockid IS NULL OR c.blockid=matched OR NOT EXISTS(SELECT FROM public.blocks old WHERE old.id=c.blockid) OR
            (s.id=c.blockid AND s.id::text=current_setting('beam_case.previous_block_id',true)))
          AND (s.id=duplicate_id OR s.id::text=current_setting('beam_case.previous_block_id',true)
            OR c.legacysupersession->'previous'=to_jsonb(s.id))
          AND b.status='confirmed' AND b.hash ~ '^[0-9A-Fa-f]{64}$'
          AND starts_with(fields->>4,'beam-late-credit-v1:')
          AND b.transactionconfirmationdata='beam-released-v1:'||upper(encode(sha256(convert_to(rawproof||':'||(fields->>4),'UTF8')),'hex'))
          AND (s.poolid,s.blockheight,s.miner,s.source,s.created,s.networkdifficulty) IS NOT DISTINCT FROM
              (b.poolid,b.blockheight,b.miner,b.source,b.created,b.networkdifficulty)
          AND lower(s.hash)=rawproof AND s.transactionconfirmationdata=fields->>4
          AND s.status='orphaned' AND s.type='beam-submission-uncertain' AND s.reward=0
          AND NOT EXISTS(SELECT FROM public.beam_proof_claims rival WHERE
              (rival.poolid,rival.proofkey,rival.claimkey)<>(pool,proof,claim)
              AND (rival.blockid IN (s.id,b.id) OR (rival.poolid=pool AND rival.proofkey=proof)))
          AND NOT EXISTS(SELECT FROM public.beam_journal_receipts j WHERE j.poolid=pool
              AND (j.proofkey IS NULL OR (j.proofkey=proof AND j.claimkey IS DISTINCT FROM claim)))
          AND NOT EXISTS(SELECT FROM public.blocks other WHERE other.poolid=pool AND other.blockheight=b.blockheight
              AND other.id NOT IN (s.id,b.id) AND (lower(other.hash)=rawproof OR
                  (other.status='confirmed' AND other.transactionconfirmationdata=b.transactionconfirmationdata)));
    IF supersession IS NULL AND (duplicate_id IS NOT NULL OR EXISTS(
        SELECT FROM public.blocks b JOIN public.blocks s ON (s.poolid,s.blockheight)=(b.poolid,b.blockheight)
        WHERE b.id=matched AND b.status='confirmed' AND starts_with(b.transactionconfirmationdata,'beam-released-v1:')
          AND s.id<>b.id AND lower(s.hash)=rawproof)) THEN
        RAISE EXCEPTION 'Missing or inconsistent Beam claim binding: verify and name the unpaid duplicate';
    END IF;
    -- Retain the witness so migration can redo the comparison, not trust a
    -- prior assertion. A still-live conflicting locator needs an explicit CAS.
    UPDATE public.beam_proof_claims c SET blockid=matched,legacyproof=rawproof,legacyoriginal=original,legacyweighttext=weight_text,
        legacysupersession=coalesce(legacysupersession,supersession)
        WHERE poolid=pool AND proofkey=proof AND claimkey=claim
          AND (legacysupersession IS NULL OR legacysupersession->'canonical'=to_jsonb(matched))
          AND (supersession IS NOT NULL OR blockid IS NULL OR blockid=matched
            OR NOT EXISTS(SELECT FROM public.blocks b WHERE b.id=c.blockid)
            OR (blockid::text=current_setting('beam_case.previous_block_id',true) AND NOT EXISTS(
                SELECT FROM public.blocks b WHERE b.id=c.blockid AND b.poolid=pool AND b.blockheight::text=split_part(proof,':',1)
                AND (lower(b.hash)=rawproof OR (starts_with(fields->>4,'beam-accepted-v1:') AND b.transactionconfirmationdata=fields->>4) OR
                    b.transactionconfirmationdata='beam-released-v1:'||upper(encode(sha256(convert_to(rawproof||':'||(fields->>4),'UTF8')),'hex'))))));
    IF NOT FOUND OR NOT EXISTS(SELECT FROM public.beam_proof_claims WHERE poolid=pool AND proofkey=proof AND claimkey=claim AND blockid=matched)
        THEN RAISE EXCEPTION 'Missing or inconsistent Beam claim binding'; END IF;
END
$bind$;
RELEASE SAVEPOINT beam_binding;
