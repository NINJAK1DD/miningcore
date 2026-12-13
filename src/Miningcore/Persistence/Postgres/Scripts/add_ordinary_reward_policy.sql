-- Stop writers first. Never infer historical policy from today's settings.
\set ON_ERROR_STOP on
ALTER TABLE blocks ADD COLUMN IF NOT EXISTS ordinaryrewardpolicy text;
-- Older, unstamped rows are checked per pool by the cutover inventory
-- and the allocator. Never apply a global height rule to unrelated chains.
DO $$ BEGIN
    IF EXISTS (SELECT FROM blocks WHERE status='confirmed' AND ordinaryrewardpolicy IS NOT NULL
        AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' GROUP BY poolid,blockheight HAVING count(*)>1)
    THEN RAISE EXCEPTION 'Duplicate custodial credits: keep wallets paused and reconcile with check-ordinary-reward-cutover.sql';
    END IF;
END $$;
CREATE INDEX IF NOT EXISTS idx_blocks_round_unresolved ON blocks(poolid, created, id)
    WHERE status IN ('pending','quarantined') AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
CREATE UNIQUE INDEX IF NOT EXISTS idx_blocks_custodial_credit ON blocks(poolid, blockheight)
    WHERE status='confirmed' AND ordinaryrewardpolicy IS NOT NULL AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';

-- Startup executes the same catalog probe. IF NOT EXISTS only checks the name.
DO $verify$
BEGIN
    IF NOT (
-- BEGIN REWARD INDEX PROBE
SELECT count(*)=2
FROM pg_catalog.pg_index i
JOIN pg_catalog.pg_class x ON x.oid=i.indexrelid
JOIN pg_catalog.pg_am am ON am.oid=x.relam
WHERE i.indrelid='blocks'::regclass AND am.amname='btree'
  AND i.indisvalid AND i.indisready AND i.indislive AND i.indimmediate
  AND i.indnkeyatts=i.indnatts AND i.indexprs IS NULL
  AND pg_catalog.pg_get_indexdef(i.indexrelid,1,true)='poolid'
  AND (
    (x.relname='idx_blocks_custodial_credit' AND i.indisunique AND i.indnkeyatts=2
      AND pg_catalog.pg_get_indexdef(i.indexrelid,2,true)='blockheight'
      AND pg_catalog.pg_get_expr(i.indpred,i.indrelid) =
        $credit$((status = 'confirmed'::text) AND (ordinaryrewardpolicy IS NOT NULL) AND (type IS DISTINCT FROM 'bitcoin-coinbase-direct'::text))$credit$)
    OR
    (x.relname='idx_blocks_round_unresolved' AND NOT i.indisunique AND i.indnkeyatts=3
      AND pg_catalog.pg_get_indexdef(i.indexrelid,2,true)='created'
      AND pg_catalog.pg_get_indexdef(i.indexrelid,3,true)='id'
      AND pg_catalog.pg_get_expr(i.indpred,i.indrelid) =
        $unresolved$((status = ANY (ARRAY['pending'::text, 'quarantined'::text])) AND (type IS DISTINCT FROM 'bitcoin-coinbase-direct'::text))$unresolved$)
  )
-- END REWARD INDEX PROBE
    ) THEN
        RAISE EXCEPTION 'Incompatible idx_blocks_custodial_credit or idx_blocks_round_unresolved: stop writers, inspect both definitions and follow docs/database.md before retrying';
    END IF;
END $verify$;
