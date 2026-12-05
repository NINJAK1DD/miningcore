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
REVOKE ALL ON beam_receipt_gate, beam_journal_receipts FROM PUBLIC;
ALTER TABLE shares ADD COLUMN IF NOT EXISTS beamproof text;
CREATE INDEX IF NOT EXISTS idx_shares_beamproof ON shares(poolid, beamproof) WHERE beamproof IS NOT NULL;
COMMIT;
