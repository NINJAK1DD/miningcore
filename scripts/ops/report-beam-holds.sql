-- Use the runtime login, database and ledger search_path. No finder data.
\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
-- Fail even on policy drift after the explicit diagnostic preflight. Holds
-- intentionally use RLS; lock their policy against concurrent DDL while reading.
LOCK TABLE miningcore_beam_control.holds, shares, blocks, beam_proof_claims IN ACCESS SHARE MODE;
DO $$ BEGIN
    IF row_security_active('shares') OR row_security_active('blocks') OR row_security_active('beam_proof_claims')
        OR NOT EXISTS(SELECT FROM pg_catalog.pg_class claims
            JOIN pg_catalog.pg_class s ON s.relnamespace=claims.relnamespace
            JOIN pg_catalog.pg_class b ON b.relnamespace=claims.relnamespace
            WHERE claims.oid='beam_proof_claims'::regclass AND s.oid='shares'::regclass AND b.oid='blocks'::regclass
              AND claims.relkind IN ('r','p') AND s.relkind IN ('r','p') AND b.relkind IN ('r','p'))
        OR NOT EXISTS(SELECT FROM miningcore_beam_control.ledgers WHERE claims='beam_proof_claims'::regclass)
        OR NOT EXISTS(SELECT FROM pg_catalog.pg_policy p WHERE p.polrelid='miningcore_beam_control.holds'::regclass
            AND p.polcmd='r' AND p.polpermissive AND 0::oid=ANY(p.polroles) AND pg_catalog.pg_get_expr(p.polqual,p.polrelid)='true')
        OR EXISTS(SELECT FROM pg_catalog.pg_policy p WHERE p.polrelid='miningcore_beam_control.holds'::regclass
            AND p.polcmd IN ('r','*') AND NOT p.polpermissive) THEN
        RAISE EXCEPTION 'Cannot establish ledger identity or hold visibility: wallet admission is unsafe';
    END IF;
END $$;
WITH identity AS (SELECT ledger FROM miningcore_beam_control.ledgers WHERE claims='beam_proof_claims'::regclass),
cases AS (
    SELECT poolid,proofkey,claimkey FROM miningcore_beam_control.holds JOIN identity USING(ledger)
    UNION SELECT poolid,proofkey,claimkey FROM beam_proof_claims WHERE outcomes=3
)
SELECT k.poolid,count(*) AS blocking_claims FROM cases k CROSS JOIN identity l
LEFT JOIN beam_proof_claims c USING(poolid,proofkey,claimkey)
LEFT JOIN blocks b ON b.poolid=c.poolid AND b.id=c.blockid
LEFT JOIN miningcore_beam_control.decisions d ON d.ledger=l.ledger
    AND (d.poolid,d.proofkey,d.claimkey)=(k.poolid,k.proofkey,k.claimkey)
WHERE NOT miningcore_beam_control.valid_decision(d.resolutionaudit,d.resolution,b.id,b.transactionconfirmationdata,
    EXISTS(SELECT FROM shares s WHERE s.poolid=k.poolid AND s.beamproof=k.proofkey),c.ordinaryposted,c.withheldweight,
    CASE WHEN d.resolutionaudit->>'restored_weight' IS NOT NULL THEN ARRAY(
            SELECT jsonb_build_array(s.miner,s.source,extract(epoch FROM s.created)*1000000+62135596800000000,
                s.networkdifficulty,s.blockheight,s.difficulty,(s.sharedifficulty IS NULL AND s.actualdifficulty IS NULL
                AND s.accountingid IS NULL AND s.accountingrole IS NULL AND s.rewardbasissatoshis IS NULL))
            FROM shares s WHERE s.poolid=c.poolid AND s.beamproof=c.proofkey LIMIT 2) END,
          c.legacyoriginal,c.claimkey,c.proofkey)
GROUP BY k.poolid ORDER BY k.poolid;
COMMIT;
