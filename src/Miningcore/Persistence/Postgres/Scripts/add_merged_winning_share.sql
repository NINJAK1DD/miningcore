-- Stop pooled merged recorders and payout writers first. No backfill:
-- a legacy response timestamp cannot identify an accounting projection.
\set ON_ERROR_STOP on
BEGIN;
ALTER TABLE blocks ADD COLUMN IF NOT EXISTS winningaccountingid UUID NULL;
COMMIT;
