-- Stop writers first. Never infer historical policy from today's settings.
\set ON_ERROR_STOP on
ALTER TABLE blocks ADD COLUMN IF NOT EXISTS ordinaryrewardpolicy text;
