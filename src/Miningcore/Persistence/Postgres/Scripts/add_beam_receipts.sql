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
-- Height alone is not a proof. Refuse an ambiguous historical install before
-- backfilling permanent holds; the restricted binding recipe verifies the receipt.
DO $$ BEGIN
    IF to_regclass('blocks') IS NOT NULL THEN
        IF EXISTS(SELECT FROM beam_proof_claims c WHERE (c.outcomes & 2)=2
            AND EXISTS(SELECT FROM blocks b WHERE b.poolid=c.poolid AND b.blockheight::text=split_part(c.proofkey,':',1)
                AND b.status='confirmed' AND starts_with(b.transactionconfirmationdata,'beam-released-v1:'))
            AND NOT EXISTS(SELECT FROM blocks own WHERE own.poolid=c.poolid AND own.id=c.blockid
                AND own.blockheight::text=split_part(c.proofkey,':',1))) THEN
            RAISE EXCEPTION 'Unbound historical Beam rejection: verify the original receipt with bind-beam-legacy-claim.sql before retrying'
                USING ERRCODE='55000';
        END IF;
    END IF;
END $$;
-- DROP COLUMN also removes both historical versions of its dependent CHECK,
-- including the intermediate CHECK that rejected normal outcomes with NULL resolution.
DO $$ BEGIN
    PERFORM set_config('miningcore.import_legacy','false',true);
    IF EXISTS(SELECT FROM pg_attribute WHERE attrelid='beam_proof_claims'::regclass AND attname='resolution' AND NOT attisdropped) THEN
        IF EXISTS(SELECT FROM beam_proof_claims WHERE resolution IS NOT NULL OR resolutionaudit IS NOT NULL) THEN
            IF to_regclass('miningcore_beam_control.legacy_archive') IS NULL THEN
                RAISE EXCEPTION 'Preserve and independently reconcile existing Beam operator decisions before upgrading' USING ERRCODE='55000';
            END IF;
            IF EXISTS(SELECT FROM beam_proof_claims c
                LEFT JOIN miningcore_beam_control.legacy_archive a ON a.ledger=current_schema()
                    AND (a.poolid,a.proofkey,a.claimkey)=(c.poolid,c.proofkey,c.claimkey)
                WHERE (c.resolution IS NOT NULL OR c.resolutionaudit IS NOT NULL)
                AND a.original IS DISTINCT FROM jsonb_build_array(c.resolution,c.resolutionaudit)) THEN
                RAISE EXCEPTION 'Historical Beam decision missing or changed since independent reconciliation' USING ERRCODE='55000';
            END IF;
            IF EXISTS(SELECT FROM miningcore_beam_control.legacy_archive a
                WHERE a.ledger=current_schema() AND NOT EXISTS(SELECT FROM beam_proof_claims c
                    WHERE (c.poolid,c.proofkey,c.claimkey)=(a.poolid,a.proofkey,a.claimkey)
                    AND jsonb_build_array(c.resolution,c.resolutionaudit)=a.original)) THEN
                RAISE EXCEPTION 'Historical Beam archive does not describe this ledger' USING ERRCODE='55000';
            END IF;
            IF EXISTS(SELECT FROM beam_proof_claims c JOIN miningcore_beam_control.legacy_archive a
                ON a.ledger=current_schema() AND (a.poolid,a.proofkey,a.claimkey)=(c.poolid,c.proofkey,c.claimkey)
                WHERE c.withheldweight IS NOT NULL) THEN
                RAISE EXCEPTION 'Historical ordinary credit still withheld: reconcile before migration' USING ERRCODE='55000';
            END IF;
            IF to_regclass('blocks') IS NOT NULL THEN
                IF EXISTS(SELECT FROM miningcore_beam_control.legacy_archive a
                    JOIN shares s ON s.poolid=a.poolid AND s.beamproof=a.proofkey
                    JOIN beam_proof_claims c ON (c.poolid,c.proofkey,c.claimkey)=(a.poolid,a.proofkey,a.claimkey)
                    JOIN blocks b ON b.poolid=s.poolid AND b.blockheight=s.blockheight AND b.id=c.blockid
                    WHERE a.ledger=current_schema() AND a.resolution=2 AND b.status='confirmed'
                    AND starts_with(b.transactionconfirmationdata,'beam-released-v1:')) THEN
                    RAISE EXCEPTION 'Rejected historical deferred credit is still in a reward window' USING ERRCODE='55000';
                END IF;
            END IF;
            PERFORM set_config('miningcore.import_legacy','true',true);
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
    PERFORM set_config('miningcore.beam_app',current_user,true);
    PERFORM set_config('miningcore.beam_path',current_setting('search_path'),true);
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
    CREATE TABLE IF NOT EXISTS miningcore_beam_control.holds (
        ledger name NOT NULL, poolid text NOT NULL, proofkey text NOT NULL, claimkey text NOT NULL,
        PRIMARY KEY(ledger,poolid,proofkey,claimkey)
    );
    IF (SELECT relowner<>session_user::regrole FROM pg_class WHERE oid='miningcore_beam_control.holds'::regclass) THEN
        RAISE EXCEPTION 'Unexpected Beam hold table owner';
    END IF;
    REVOKE ALL ON miningcore_beam_control.holds FROM PUBLIC;
    IF EXISTS(SELECT FROM pg_class c,LATERAL aclexplode(c.relacl) a
        WHERE c.oid='miningcore_beam_control.holds'::regclass AND a.grantee<>c.relowner
        AND (a.privilege_type NOT IN ('SELECT','INSERT') OR a.is_grantable))
        OR EXISTS(SELECT FROM pg_attribute WHERE attrelid='miningcore_beam_control.holds'::regclass AND attacl IS NOT NULL) THEN
        RAISE EXCEPTION 'Review unsafe privileges on the Beam hold store before continuing';
    END IF;
    -- Shared databases can contain more than one ledger. An INSERT grant is
    -- insufficient to register a hold in a ledger this writer cannot populate.
    ALTER TABLE miningcore_beam_control.holds ENABLE ROW LEVEL SECURITY;
    DROP POLICY IF EXISTS beam_hold_reader ON miningcore_beam_control.holds;
    DROP POLICY IF EXISTS beam_hold_writer ON miningcore_beam_control.holds;
    DROP POLICY IF EXISTS beam_hold_ledger ON miningcore_beam_control.holds;
    CREATE POLICY beam_hold_reader ON miningcore_beam_control.holds FOR SELECT USING (true);
    CREATE POLICY beam_hold_writer ON miningcore_beam_control.holds FOR INSERT WITH CHECK (true);
    CREATE POLICY beam_hold_ledger ON miningcore_beam_control.holds AS RESTRICTIVE FOR INSERT WITH CHECK (
        EXISTS(SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=ledger AND c.relname='beam_proof_claims' AND c.relkind='r'
              AND pg_catalog.has_table_privilege(current_user,c.oid,'INSERT')));
    EXECUTE format('GRANT SELECT, INSERT ON miningcore_beam_control.holds TO %I',app);
    EXECUTE format('GRANT USAGE ON SCHEMA miningcore_beam_control TO %I',app);
    EXECUTE format('GRANT SELECT ON miningcore_beam_control.decisions TO %I',app);
    IF current_setting('miningcore.import_legacy')='true' THEN
        IF (SELECT relowner<>session_user::regrole FROM pg_class WHERE oid='miningcore_beam_control.legacy_archive'::regclass)
            OR EXISTS(SELECT FROM pg_class c,LATERAL aclexplode(c.relacl) a WHERE c.oid='miningcore_beam_control.legacy_archive'::regclass
                AND a.grantee<>c.relowner AND (a.privilege_type<>'SELECT' OR a.is_grantable))
            OR EXISTS(SELECT FROM pg_attribute WHERE attrelid='miningcore_beam_control.legacy_archive'::regclass AND attacl IS NOT NULL) THEN
            RAISE EXCEPTION 'Unsafe historical Beam archive privileges';
        END IF;
        INSERT INTO miningcore_beam_control.decisions
            SELECT ledger,poolid,proofkey,claimkey,resolution,resolutionaudit FROM miningcore_beam_control.legacy_archive
            WHERE ledger=ns ON CONFLICT DO NOTHING;
        IF EXISTS(SELECT FROM miningcore_beam_control.legacy_archive a JOIN miningcore_beam_control.decisions d
            USING(ledger,poolid,proofkey,claimkey) WHERE a.ledger=ns AND (a.resolution,a.resolutionaudit)
            IS DISTINCT FROM (d.resolution,d.resolutionaudit)) THEN RAISE EXCEPTION 'Historical Beam decision conflicts with protected store'; END IF;
    END IF;
END $$;
SELECT pg_catalog.set_config('role',current_setting('miningcore.beam_app'),true),
    pg_catalog.set_config('search_path',current_setting('miningcore.beam_path'),true);
INSERT INTO miningcore_beam_control.holds(ledger,poolid,proofkey,claimkey)
    SELECT current_schema(),poolid,proofkey,claimkey FROM beam_proof_claims WHERE outcomes=3 ON CONFLICT DO NOTHING;
DO $$ BEGIN
    IF to_regclass('blocks') IS NOT NULL THEN
        INSERT INTO miningcore_beam_control.holds(ledger,poolid,proofkey,claimkey)
            SELECT current_schema(),c.poolid,c.proofkey,c.claimkey FROM beam_proof_claims c
            JOIN blocks b ON b.poolid=c.poolid AND b.blockheight::text=split_part(c.proofkey,':',1)
            WHERE c.outcomes=2 AND b.status='confirmed'
              AND starts_with(b.transactionconfirmationdata,'beam-released-v1:')
              AND c.blockid=b.id
            ON CONFLICT DO NOTHING;
    END IF;
END $$;
COMMIT;
