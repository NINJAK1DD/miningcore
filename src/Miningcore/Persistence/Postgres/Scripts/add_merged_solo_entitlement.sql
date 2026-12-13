-- Stop merged writers first. NULL is deliberately NOT inferred from the
-- current pool config, absence of an accounting ID, or absence of a commission.
\set ON_ERROR_STOP on
BEGIN;
ALTER TABLE blocks ADD COLUMN IF NOT EXISTS mergedsoloentitlement boolean;
COMMIT;
