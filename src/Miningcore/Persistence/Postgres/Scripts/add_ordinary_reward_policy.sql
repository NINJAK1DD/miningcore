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
