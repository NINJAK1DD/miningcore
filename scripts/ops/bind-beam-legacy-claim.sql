-- Stopped writers, standard public ledger, one restricted shares-owner transaction.
-- Reconstruct only the missing identifier: never change credit or authorize a payout.
SAVEPOINT beam_binding;
SET LOCAL search_path=pg_catalog,pg_temp;
DO $bind$
DECLARE
    pool text:=current_setting('beam_case.pool'); proof text:=current_setting('beam_case.proof');
    claim text:=current_setting('beam_case.claim'); original text:=current_setting('beam_case.original_claim');
    rawproof text:=lower(current_setting('beam_case.proof_hex')); target bigint:=current_setting('beam_case.block_id')::bigint;
    fields jsonb:=original::jsonb; matched bigint;
    weight_text text:=current_setting('beam_case.weight_text',true);
BEGIN
    IF current_user<>(SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid='public.shares'::regclass)
        OR (SELECT rolsuper FROM pg_roles WHERE rolname=current_user)
        OR current_setting('beam_case.database')<>current_database()
        OR rawproof !~ '^[0-9a-f]{224}$' OR jsonb_array_length(fields)<>5
        OR upper(encode(sha256(convert_to(original,'UTF8')),'hex')) IS DISTINCT FROM claim THEN
        RAISE EXCEPTION 'Invalid restricted owner or original Beam attribution';
    END IF;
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
        ADD COLUMN IF NOT EXISTS legacyoriginal text, ADD COLUMN IF NOT EXISTS legacyweighttext text;
    -- Retain the witness so migration can redo the comparison, not trust a
    -- prior assertion. A still-live conflicting locator needs an explicit CAS.
    UPDATE public.beam_proof_claims c SET blockid=matched,legacyproof=rawproof,legacyoriginal=original,legacyweighttext=weight_text
        WHERE poolid=pool AND proofkey=proof AND claimkey=claim AND (blockid IS NULL OR blockid=matched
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
