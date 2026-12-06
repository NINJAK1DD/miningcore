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
-- Earlier development builds restored weight without a physical proof key.
-- Do not infer identity or run the rest of the migration on an ambiguous ledger.
DO $$ BEGIN
    IF to_regclass('blocks') IS NOT NULL THEN
        IF EXISTS(SELECT FROM blocks b JOIN shares s ON s.poolid=b.poolid AND s.blockheight=b.blockheight
                  AND s.miner=b.miner AND s.created=b.created AND s.source IS NOT DISTINCT FROM b.source
                  AND s.networkdifficulty=b.networkdifficulty
                  WHERE b.status='confirmed' AND starts_with(b.transactionconfirmationdata,'beam-released-v1:')
                  AND s.beamproof IS NULL) THEN
            RAISE EXCEPTION 'Ambiguous untagged restored Beam credit: keep writers stopped and reconcile original receipts (docs/database.md)'
                USING ERRCODE='55000';
        END IF;
    END IF;
END $$;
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
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS blockid bigint;
-- Credit belongs to the validated ordinary share, not the block reward.
-- NULL means unknown/legacy, never permission to recreate consumed weight.
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS withheldweight double precision
    CHECK(withheldweight > 0 AND withheldweight < 'Infinity'::double precision);
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS ordinaryposted boolean;
-- DROP COLUMN also removes both historical versions of its dependent CHECK,
-- including the intermediate CHECK that rejected normal outcomes with NULL resolution.
DO $$ BEGIN
    IF EXISTS(SELECT FROM pg_attribute WHERE attrelid='beam_proof_claims'::regclass AND attname='resolution' AND NOT attisdropped) THEN
        IF EXISTS(SELECT FROM beam_proof_claims WHERE resolution IS NOT NULL OR resolutionaudit IS NOT NULL) THEN
            RAISE EXCEPTION 'Preserve and independently reconcile existing Beam operator decisions before upgrading' USING ERRCODE='55000';
        END IF;
    END IF;
END $$;
ALTER TABLE beam_proof_claims DROP COLUMN IF EXISTS resolutionaudit, DROP COLUMN IF EXISTS resolution;
REVOKE ALL ON beam_proof_claims FROM PUBLIC;
-- Do not resolve a same-named index on a different table via search_path.
DO $$ DECLARE obsolete regclass;
BEGIN
    SELECT i.indexrelid INTO obsolete FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
    WHERE i.indrelid='shares'::regclass AND c.relname='idx_shares_beam_legacy_finder';
    IF obsolete IS NOT NULL THEN EXECUTE format('DROP INDEX %s',obsolete); END IF;
END $$;
-- The ledger role cannot adjudicate its own conflicting observations.
DO $$ BEGIN
    PERFORM set_config('miningcore.beam_namespace',current_schema(),true);
END $$;
SET LOCAL ROLE NONE;
SET LOCAL search_path=pg_catalog,pg_temp;
DO $$ DECLARE
    ns name := current_setting('miningcore.beam_namespace');
    app name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO STRICT app FROM pg_class WHERE oid=format('%I.shares',ns)::regclass;
    IF pg_has_role(app,session_user,'MEMBER') AND NOT (app=session_user AND
        (SELECT rolsuper FROM pg_roles WHERE rolname=session_user)) THEN
        RAISE EXCEPTION 'Use a separate Beam decision administrator; SET ROLE to the shares owner before running migration';
    END IF;
    PERFORM pg_advisory_xact_lock(1111834960,0);
    CREATE SCHEMA IF NOT EXISTS miningcore_beam_control;
    IF (SELECT nspowner<>session_user::regrole FROM pg_namespace WHERE nspname='miningcore_beam_control') THEN
        RAISE EXCEPTION 'Unexpected Beam decision schema owner';
    END IF;
    CREATE TABLE IF NOT EXISTS miningcore_beam_control.decisions (
        ledger name NOT NULL, poolid text NOT NULL, proofkey text NOT NULL, claimkey text NOT NULL,
        resolution smallint NOT NULL CHECK(resolution IN (1,2)), resolutionaudit jsonb NOT NULL,
        PRIMARY KEY(ledger,poolid,proofkey,claimkey)
    );
    IF (SELECT relowner<>session_user::regrole FROM pg_class WHERE oid='miningcore_beam_control.decisions'::regclass) THEN
        RAISE EXCEPTION 'Unexpected Beam decision table owner';
    END IF;
    -- Reject unsafe historical/default grants instead of silently adopting writable evidence.
    REVOKE ALL ON SCHEMA miningcore_beam_control FROM PUBLIC;
    REVOKE ALL ON miningcore_beam_control.decisions FROM PUBLIC;
    IF EXISTS(SELECT FROM pg_namespace n,LATERAL aclexplode(n.nspacl) a
        WHERE n.nspname='miningcore_beam_control' AND a.grantee<>n.nspowner AND (a.privilege_type<>'USAGE' OR a.is_grantable))
        OR EXISTS(SELECT FROM pg_class c,LATERAL aclexplode(c.relacl) a
        WHERE c.oid='miningcore_beam_control.decisions'::regclass AND a.grantee<>c.relowner AND (a.privilege_type<>'SELECT' OR a.is_grantable))
        OR EXISTS(SELECT FROM pg_attribute WHERE attrelid='miningcore_beam_control.decisions'::regclass AND attacl IS NOT NULL) THEN
        RAISE EXCEPTION 'Review unsafe privileges on the Beam decision store before continuing';
    END IF;
    EXECUTE format('GRANT USAGE ON SCHEMA miningcore_beam_control TO %I',app);
    EXECUTE format('GRANT SELECT ON miningcore_beam_control.decisions TO %I',app);
END $$;
COMMIT;
