-- Optional performance indexes. Run as the table owner on the intended
-- database with all writers stopped; no balances or block rows are changed.
BEGIN;
CREATE INDEX IF NOT EXISTS idx_shares_pool_height_created ON shares(poolid, blockheight, created);
CREATE INDEX IF NOT EXISTS idx_blocks_round_settled ON blocks(poolid, created, id)
    WHERE status='confirmed' AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
CREATE INDEX IF NOT EXISTS idx_blocks_round_unresolved ON blocks(poolid, created, id)
    WHERE status IN ('pending','quarantined') AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
COMMIT;
