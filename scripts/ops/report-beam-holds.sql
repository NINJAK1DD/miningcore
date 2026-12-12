-- Use the runtime login, database and ledger search_path. No finder data.
\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
-- Fail even on policy drift after the explicit diagnostic preflight. Holds
-- intentionally use RLS; lock their policy against concurrent DDL while reading.
LOCK TABLE miningcore_beam_control.holds, shares, blocks, beam_proof_claims IN ACCESS SHARE MODE;
DO $$ BEGIN
    IF NOT (SELECT count(*)=6 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_class claims ON claims.oid='beam_proof_claims'::regclass AND claims.relnamespace=t.relnamespace
            WHERE t.oid=ANY(ARRAY['beam_proof_claims'::regclass,'shares'::regclass,'blocks'::regclass,
                'beam_journal_receipts'::regclass,'beam_receipt_gate'::regclass,'beam_receipt_windows'::regclass])
              AND t.relkind IN ('r','p') AND NOT row_security_active(t.oid))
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
, blocking AS (SELECT k.poolid FROM cases k CROSS JOIN identity l
LEFT JOIN beam_proof_claims c USING(poolid,proofkey,claimkey)
LEFT JOIN blocks b ON b.poolid=c.poolid AND b.id=c.blockid
LEFT JOIN miningcore_beam_control.decisions d ON d.ledger=l.ledger
    AND (d.poolid,d.proofkey,d.claimkey)=(k.poolid,k.proofkey,k.claimkey)
WHERE NOT miningcore_beam_control.valid_decision(d.resolutionaudit,d.resolution,to_jsonb(b),to_jsonb(c),
            CASE WHEN d.resolution IS NOT NULL THEN ARRAY(SELECT to_jsonb(s) FROM shares s
                WHERE s.poolid=c.poolid AND s.beamproof=c.proofkey LIMIT 2) END)
UNION ALL SELECT w.poolid FROM beam_receipt_windows w LEFT JOIN blocks b
            ON b.poolid=w.poolid AND b.blockheight=w.height AND b.status='confirmed'
        WHERE w.allocatedmarker IS NOT NULL GROUP BY w.poolid,w.height,w.allocatedmarker
        HAVING count(b.id)<>1 OR NOT bool_and(w.allocatedmarker=CASE
            WHEN starts_with(b.transactionconfirmationdata,'beam-released-v1:') THEN b.transactionconfirmationdata
            ELSE jsonb_build_array('ordinary-v1',b.id,lower(b.hash),b.transactionconfirmationdata)::text END)
UNION ALL SELECT disputed.poolid FROM (
    SELECT poolid,blockheight,created FROM blocks WHERE status IN ('pending','quarantined')
    UNION ALL SELECT poolid,height,observed FROM beam_journal_receipts
) disputed
WHERE NOT EXISTS (SELECT FROM blocks original WHERE original.poolid=disputed.poolid
    AND original.status='confirmed' AND original.blockheight=disputed.blockheight)
  AND EXISTS (SELECT FROM blocks paid JOIN beam_receipt_gate gate USING(poolid)
    WHERE paid.poolid=disputed.poolid AND paid.status='confirmed'
      AND NOT EXISTS (SELECT FROM beam_receipt_windows allocation WHERE allocation.poolid=paid.poolid
        AND allocation.height=paid.blockheight AND allocation.allocatedmarker IS NOT NULL AND allocation.soloallocation IS TRUE)
      AND (disputed.blockheight IS NULL OR disputed.created IS NULL OR paid.blockheight>disputed.blockheight
           OR (paid.blockheight<>disputed.blockheight AND paid.created>=disputed.created)))
UNION ALL SELECT poolid FROM blocks WHERE status IN ('pending','quarantined') AND type IS DISTINCT FROM 'beam-submission-uncertain'
    AND (starts_with(transactionconfirmationdata,'beam-late-credit-v1:') OR starts_with(transactionconfirmationdata,'beam-ready-v1:')))
SELECT poolid,count(*) AS blocking_claims FROM blocking GROUP BY poolid ORDER BY poolid;
COMMIT;
