-- Stop all writers first. Run as the non-superuser owner of shares.
\set ON_ERROR_STOP on
BEGIN;
DO $$ BEGIN
    IF current_user <> (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid='shares'::regclass)
       OR (SELECT rolsuper FROM pg_roles WHERE rolname=current_user) THEN
        RAISE EXCEPTION 'Run as the non-superuser owner of shares';
    END IF;
END $$;
CREATE TABLE IF NOT EXISTS beam_receipt_gate (
    poolid text PRIMARY KEY, revision bigint NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS beam_journal_receipts (
    poolid text NOT NULL REFERENCES beam_receipt_gate(poolid), receipt text NOT NULL,
    record text NOT NULL, proofkey text, claimkey text, PRIMARY KEY(poolid, receipt)
);
CREATE TABLE IF NOT EXISTS beam_receipt_windows (
    poolid text NOT NULL REFERENCES beam_receipt_gate(poolid), height bigint NOT NULL,
    earliest timestamptz, revision bigint NOT NULL, PRIMARY KEY(poolid,height)
);
ALTER TABLE beam_journal_receipts ADD COLUMN IF NOT EXISTS height bigint;
ALTER TABLE beam_journal_receipts ADD COLUMN IF NOT EXISTS observed timestamptz;
ALTER TABLE beam_journal_receipts ADD COLUMN IF NOT EXISTS accepted boolean;
ALTER TABLE beam_journal_receipts ADD COLUMN IF NOT EXISTS outcomepending boolean NOT NULL DEFAULT false;
ALTER TABLE beam_journal_receipts ADD COLUMN IF NOT EXISTS materializedminer text;
REVOKE ALL ON beam_receipt_gate, beam_journal_receipts, beam_receipt_windows FROM PUBLIC;
ALTER TABLE shares ADD COLUMN IF NOT EXISTS beamproof text;
CREATE INDEX IF NOT EXISTS idx_shares_beamproof ON shares(poolid, beamproof) WHERE beamproof IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_beam_windows_earliest ON beam_receipt_windows(poolid,earliest);
CREATE INDEX IF NOT EXISTS idx_beam_windows_revision ON beam_receipt_windows(poolid,revision DESC) INCLUDE (height,earliest);
-- The public block hash changes on confirmation. Keep its immutable claim
-- identity and both possible definitive observations independently of inbox GC.
CREATE TABLE IF NOT EXISTS beam_proof_claims (
    poolid text NOT NULL, proofkey text NOT NULL, claimkey text NOT NULL,
    outcomes smallint NOT NULL DEFAULT 0 CHECK(outcomes BETWEEN 0 AND 3),
    PRIMARY KEY(poolid,proofkey,claimkey)
);
CREATE INDEX IF NOT EXISTS idx_beam_outcome_conflicts ON beam_proof_claims(poolid) WHERE outcomes=3;
REVOKE ALL ON beam_proof_claims FROM PUBLIC;
-- Do not resolve a same-named index on a different table via search_path.
DO $$ DECLARE obsolete regclass;
BEGIN
    SELECT i.indexrelid INTO obsolete FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
    WHERE i.indrelid='shares'::regclass AND c.relname='idx_shares_beam_legacy_finder';
    IF obsolete IS NOT NULL THEN EXECUTE format('DROP INDEX %s',obsolete); END IF;
END $$;
COMMIT;
