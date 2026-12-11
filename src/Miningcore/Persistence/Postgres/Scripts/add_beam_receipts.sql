-- Stop all writers first. Run as the non-superuser owner of shares.
\set ON_ERROR_STOP on
BEGIN;
DO $$ BEGIN
    IF current_user <> (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid='shares'::regclass)
       OR (SELECT rolsuper FROM pg_roles WHERE rolname=current_user) THEN
        RAISE EXCEPTION 'Run as the non-superuser owner of shares';
    END IF;
    IF EXISTS(SELECT FROM pg_class WHERE oid=ANY(ARRAY[to_regclass('shares'),to_regclass('blocks'),
            to_regclass('beam_proof_claims'),to_regclass('beam_journal_receipts'),to_regclass('beam_receipt_windows'),to_regclass('beam_receipt_gate')]) AND
            (relnamespace<>current_schema()::regnamespace OR relkind NOT IN ('r','p'))) THEN
        RAISE EXCEPTION 'Beam migration requires one ledger schema; check search_path' USING ERRCODE='55000';
    END IF;
    IF EXISTS(SELECT FROM unnest(ARRAY[to_regclass('shares'),to_regclass('blocks'),to_regclass('beam_proof_claims')]) r
              WHERE row_security_active(r)) THEN
        RAISE EXCEPTION 'Beam migration requires unfiltered ledger reads' USING ERRCODE='55000';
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
ALTER TABLE beam_receipt_windows ADD COLUMN IF NOT EXISTS allocatedmarker text;
-- NULL means unknown historical policy, never infer SOLO from current settings.
ALTER TABLE beam_receipt_windows ADD COLUMN IF NOT EXISTS soloallocation boolean;
CREATE INDEX IF NOT EXISTS idx_beam_allocated_heights ON beam_receipt_windows(poolid,height) WHERE allocatedmarker IS NOT NULL;
-- Previously released weights may already have been consumed. Preserve the
-- financial fact by height independently of mutable block and share rows.
DO $$ BEGIN
    IF to_regclass('blocks') IS NOT NULL THEN
        IF EXISTS(SELECT FROM blocks WHERE status='confirmed' AND
            (starts_with(transactionconfirmationdata,'beam-released-v1:') OR starts_with(transactionconfirmationdata,'beam-accepted-v1:'))
            GROUP BY poolid,blockheight HAVING count(*)>1) THEN
            RAISE EXCEPTION 'Multiple confirmed Beam allocations at one height; reconcile the financial ledger before migration'
                USING ERRCODE='55000';
        END IF;
        INSERT INTO beam_receipt_gate(poolid)
            SELECT DISTINCT poolid FROM blocks WHERE status='confirmed' AND
                (starts_with(transactionconfirmationdata,'beam-released-v1:') OR starts_with(transactionconfirmationdata,'beam-accepted-v1:'))
            ON CONFLICT DO NOTHING;
        INSERT INTO beam_receipt_windows(poolid,height,revision,allocatedmarker)
            SELECT poolid,blockheight,0,CASE WHEN starts_with(transactionconfirmationdata,'beam-released-v1:')
                THEN transactionconfirmationdata ELSE jsonb_build_array('ordinary-v1',id,lower(hash),transactionconfirmationdata)::text END FROM blocks
            WHERE status='confirmed' AND
                (starts_with(transactionconfirmationdata,'beam-released-v1:') OR starts_with(transactionconfirmationdata,'beam-accepted-v1:'))
            ON CONFLICT(poolid,height) DO UPDATE SET allocatedmarker=excluded.allocatedmarker
            WHERE beam_receipt_windows.allocatedmarker IS NULL;
    END IF;
END $$;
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
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS legacyproof text,
    ADD COLUMN IF NOT EXISTS legacyoriginal text, ADD COLUMN IF NOT EXISTS legacyweighttext text,
    ADD COLUMN IF NOT EXISTS legacysupersession jsonb;
-- Height alone is not a proof. Refuse an ambiguous historical install before
-- backfilling permanent holds; the restricted binding recipe verifies the receipt.
DO $$ BEGIN
    IF to_regclass('blocks') IS NOT NULL THEN
        IF EXISTS(SELECT FROM beam_proof_claims c WHERE ((to_jsonb(c)->>'resolution') IS NOT NULL OR ((c.outcomes & 2)=2
            AND EXISTS(SELECT FROM blocks b WHERE b.poolid=c.poolid AND b.blockheight::text=split_part(c.proofkey,':',1)
                AND b.status='confirmed' AND starts_with(b.transactionconfirmationdata,'beam-released-v1:'))))
            AND NOT EXISTS(SELECT FROM blocks own WHERE own.poolid=c.poolid AND own.id=c.blockid
                AND CASE WHEN c.legacyproof ~ '^[0-9a-f]{224}$' THEN
                    c.proofkey=own.blockheight::text||':'||upper(encode(sha256(decode(c.legacyproof,'hex')),'hex'))
                    AND c.claimkey=upper(encode(sha256(convert_to(c.legacyoriginal,'UTF8')),'hex'))
                    AND jsonb_array_length(c.legacyoriginal::jsonb)=5
                    AND (own.miner,own.source,extract(epoch FROM own.created)*1000000+62135596800000000,own.networkdifficulty)
                        IS NOT DISTINCT FROM (c.legacyoriginal::jsonb->>0,c.legacyoriginal::jsonb->>1,
                          (c.legacyoriginal::jsonb->>2)::numeric,(c.legacyoriginal::jsonb->>3)::float8)
                    AND ((lower(own.hash)=c.legacyproof AND regexp_replace(own.transactionconfirmationdata,'^beam-ready-v1:','beam-late-credit-v1:')=c.legacyoriginal::jsonb->>4)
                      OR (own.status='confirmed' AND own.hash ~ '^[0-9A-Fa-f]{64}$' AND starts_with(c.legacyoriginal::jsonb->>4,'beam-late-credit-v1:') AND own.transactionconfirmationdata=
                        'beam-released-v1:'||upper(encode(sha256(convert_to(c.legacyproof||':'||(c.legacyoriginal::jsonb->>4),'UTF8')),'hex')))
                      OR (own.status='confirmed' AND own.hash ~ '^[0-9A-Fa-f]{64}$' AND own.transactionconfirmationdata=c.legacyoriginal::jsonb->>4 AND own.transactionconfirmationdata=
                        'beam-accepted-v1:'||upper(encode(sha256(convert_to(c.legacyproof||':beam-late-credit-v1:'||c.legacyweighttext,'UTF8')),'hex'))))
                    ELSE false END
                -- A surviving raw duplicate is not an alternative to the
                -- same receipt's already-paid canonical row.
                AND NOT EXISTS(SELECT FROM blocks paid WHERE paid.poolid=own.poolid
                    AND paid.blockheight=own.blockheight AND paid.id<>own.id AND paid.status='confirmed'
                    AND starts_with(c.legacyoriginal::jsonb->>4,'beam-late-credit-v1:')
                    AND paid.transactionconfirmationdata='beam-released-v1:'||upper(encode(sha256(convert_to(
                        c.legacyproof||':'||(c.legacyoriginal::jsonb->>4),'UTF8')),'hex'))))) THEN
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
                WHERE c.withheldweight IS NOT NULL AND c.resolution=a.resolution) THEN
                RAISE EXCEPTION 'Historical ordinary credit still withheld: reconcile before migration' USING ERRCODE='55000';
            END IF;
            IF to_regclass('blocks') IS NOT NULL THEN
                IF EXISTS(SELECT FROM miningcore_beam_control.legacy_archive a
                    JOIN beam_proof_claims c USING(poolid,proofkey,claimkey)
                    LEFT JOIN blocks b ON b.poolid=c.poolid AND b.id=c.blockid
                    WHERE a.ledger=current_schema() AND (b.id IS NULL
                      OR coalesce(to_jsonb(a)->'binding_review'->'blockid',a.resolutionaudit->'blockid') IS DISTINCT FROM to_jsonb(b.id)
                      OR coalesce(to_jsonb(a)->'binding_review'->>'previous_marker',a.resolutionaudit->>'previous_marker') IS DISTINCT FROM b.transactionconfirmationdata
                      OR (jsonb_typeof(to_jsonb(a)->'binding_review')='object' AND
                        to_jsonb(a)->'binding_review'->>'prior_audit_sha256' IS DISTINCT FROM encode(sha256(convert_to(a.resolutionaudit::text,'UTF8')),'hex')))) THEN
                    RAISE EXCEPTION 'Historical Beam decision requires verified original block and marker before import' USING ERRCODE='55000';
                END IF;
                IF EXISTS(SELECT FROM miningcore_beam_control.legacy_archive a
                    JOIN shares s ON s.poolid=a.poolid AND s.beamproof=a.proofkey
                    JOIN beam_proof_claims c ON (c.poolid,c.proofkey,c.claimkey)=(a.poolid,a.proofkey,a.claimkey)
                    JOIN blocks b ON b.poolid=s.poolid AND b.blockheight=s.blockheight AND b.id=c.blockid
                    WHERE a.ledger=current_schema() AND a.resolution=2 AND c.resolution=a.resolution AND b.status='confirmed'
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
    conflict boolean;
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
    IF EXISTS(SELECT FROM miningcore_beam_control.decisions WHERE ledger=ns AND resolutionaudit ? 'legacy'
        AND (resolutionaudit->'legacy'->>0)::smallint IS DISTINCT FROM resolution) THEN
        RAISE EXCEPTION 'Previously imported overturned Beam verdict: restore and reconcile the pre-import backup before activation';
    END IF;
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
    -- regclass follows the physical relation across a schema rename. Pool IDs
    -- are scoped to this administrator-registered ledger, never database-wide.
    CREATE TABLE IF NOT EXISTS miningcore_beam_control.ledgers (
        ledger name PRIMARY KEY, claims regclass NOT NULL UNIQUE);
    IF (SELECT relowner<>session_user::regrole OR relrowsecurity FROM pg_class
        WHERE oid='miningcore_beam_control.ledgers'::regclass) OR EXISTS(
        SELECT FROM pg_class c,LATERAL aclexplode(c.relacl) a
        WHERE c.oid='miningcore_beam_control.ledgers'::regclass AND a.grantee<>c.relowner
          AND (a.privilege_type<>'SELECT' OR a.is_grantable)) OR EXISTS(
        SELECT FROM pg_attribute WHERE attrelid='miningcore_beam_control.ledgers'::regclass AND attacl IS NOT NULL) THEN
        RAISE EXCEPTION 'Unsafe Beam ledger registry privileges';
    END IF;
    GRANT SELECT ON miningcore_beam_control.ledgers TO PUBLIC;
    -- Older control records used names alone. Never infer a new registration
    -- while a historical name has no corresponding claims table.
    IF EXISTS(SELECT FROM (SELECT ledger FROM miningcore_beam_control.holds UNION
              SELECT ledger FROM miningcore_beam_control.decisions) old
          WHERE NOT EXISTS(SELECT FROM miningcore_beam_control.ledgers l WHERE l.ledger=old.ledger)
          AND to_regclass(format('%I.beam_proof_claims',old.ledger)) IS NULL) THEN
        RAISE EXCEPTION 'Unregistered historical Beam ledger: restore original schema names before installation';
    END IF;
    INSERT INTO miningcore_beam_control.ledgers VALUES(ns,format('%I.beam_proof_claims',ns)::regclass)
        ON CONFLICT DO NOTHING;
    PERFORM set_config('miningcore.new_beam_registration',FOUND::text,true);
    IF current_setting('miningcore.new_beam_registration')::boolean AND
        nullif(current_setting('miningcore.reviewed_beam_ledger_pair',true),'') IS NOT NULL THEN
        -- The administrator freezes the explicitly reviewed peer without
        -- granting the restricted owner any right to write that ledger.
        DECLARE peer record;
        BEGIN
            SELECT n.nspname,t.relname INTO STRICT peer FROM pg_class t JOIN pg_namespace n ON n.oid=t.relnamespace
                WHERE t.relname='beam_proof_claims' AND t.relkind='r' AND t.relpersistence<>'t' AND n.nspname<>ns
                  AND current_setting('miningcore.reviewed_beam_ledger_pair')=
                      (format('%I.beam_proof_claims',ns)::regclass::oid)::text||','||t.oid::text;
            EXECUTE format('LOCK TABLE ONLY %I.beam_proof_claims, ONLY %I.%I IN SHARE MODE NOWAIT',ns,peer.nspname,peer.relname);
        END;
    END IF;
    IF NOT EXISTS(SELECT FROM miningcore_beam_control.ledgers l WHERE l.ledger=ns
        AND l.claims=format('%I.beam_proof_claims',ns)::regclass) THEN
        RAISE EXCEPTION 'Beam ledger registration changed: restore the original schema before migration';
    END IF;
    -- The obligation comes from the protected receipt, not just today's block
    -- marker. A confirmed release cannot become a different commitment later.
    DROP FUNCTION IF EXISTS miningcore_beam_control.valid_decision(jsonb,smallint,bigint,text,boolean);
    DROP FUNCTION IF EXISTS miningcore_beam_control.valid_decision(jsonb,smallint,bigint,text,boolean,boolean,double precision);
    DROP FUNCTION IF EXISTS miningcore_beam_control.valid_decision(jsonb,smallint,bigint,text,boolean,boolean,double precision,jsonb[],text,text,text);
    -- Project surviving share evidence here, identically for all callers.
    CREATE OR REPLACE FUNCTION miningcore_beam_control.valid_decision(
        audit jsonb, verdict smallint, b jsonb, c jsonb, survivors jsonb[])
    RETURNS boolean LANGUAGE plpgsql STABLE PARALLEL UNSAFE SET search_path=pg_catalog AS $valid$
    DECLARE
        orig jsonb;
        raw text := c->>'legacyproof'; baseline text;
        prior text := audit->>'previous_marker'; live text := b->>'transactionconfirmationdata';
        weight_text text := c->>'legacyweighttext'; weight float8; released text; s jsonb;
    BEGIN
        orig:=(c->>'legacyoriginal')::jsonb;
        baseline:=orig->>4;
        IF NOT coalesce(current_setting('extra_float_digits')::int>0 AND verdict IN (1,2) AND audit->'blockid'=b->'id' AND c->'blockid'=b->'id'
            AND jsonb_array_length(orig)=5 AND c->>'claimkey'=upper(encode(sha256(convert_to(c->>'legacyoriginal','UTF8')),'hex'))
            AND raw ~ '^[0-9a-f]{224}$' AND c->>'proofkey'=(b->>'blockheight')||':'||upper(encode(sha256(decode(raw,'hex')),'hex'))
            AND jsonb_build_array(b->'miner',b->'source',extract(epoch FROM (b->>'created')::timestamptz)*1000000+62135596800000000,
                                  b->'networkdifficulty')=orig-4
            AND c->>'withheldweight' IS NULL AND (c->>'ordinaryposted')::boolean IS DISTINCT FROM false
            AND cardinality(survivors) BETWEEN 0 AND 2,false) THEN RETURN false; END IF;
        IF starts_with(baseline,'beam-accepted-v1:') THEN
            IF NOT coalesce(weight_text ~ '^[0-9]+([.][0-9]+)?([Ee][+-]?[0-9]+)?$'
                AND baseline='beam-accepted-v1:'||upper(encode(sha256(convert_to(raw||':beam-late-credit-v1:'||weight_text,'UTF8')),'hex'))
                AND prior=baseline AND live=baseline AND (lower(b->>'hash')=raw OR
                      (b->>'status'='confirmed' AND b->>'hash' ~ '^[0-9a-fA-F]{64}$')),false) THEN RETURN false; END IF;
            weight:=weight_text::float8;
            IF NOT (weight>0 AND weight<'Infinity'::float8 AND weight<=(b->>'networkdifficulty')::float8)
                OR (audit->>'restored_weight' IS NOT NULL AND ((audit->>'restored_weight')::float8 IS DISTINCT FROM weight
                    OR (c->>'ordinaryposted')::boolean IS DISTINCT FROM true))
                OR (audit->>'verified_weight' IS NOT NULL AND (audit->>'verified_weight')::float8 IS DISTINCT FROM weight)
                THEN RETURN false; END IF;
            IF verdict=2 AND NOT coalesce(CASE WHEN audit->>'previous_status'='confirmed' THEN b->>'status'='confirmed'
                    ELSE b->>'status'='orphaned' AND coalesce((b->>'reward')::numeric,0)=0 END,false)
                THEN RETURN false; END IF;
        ELSE
            IF NOT coalesce(baseline ~ '^beam-late-credit-v1:[0-9]+([.][0-9]+)?([Ee][+-]?[0-9]+)?$',false) THEN RETURN false; END IF;
            weight:=split_part(baseline,':',2)::float8;
            released:='beam-released-v1:'||upper(encode(sha256(convert_to(raw||':'||baseline,'UTF8')),'hex'));
            IF NOT coalesce(weight>0 AND weight<'Infinity'::float8 AND weight<=(b->>'networkdifficulty')::float8
                AND prior IN (baseline,replace(baseline,'beam-late-credit-v1:','beam-ready-v1:'),released),false) THEN RETURN false; END IF;
            IF b->>'status'<>'confirmed' THEN
                RETURN coalesce(b->>'type'='beam-submission-uncertain' AND cardinality(survivors)=0 AND prior<>released AND lower(b->>'hash')=raw
                    AND live IN (baseline,replace(baseline,'beam-late-credit-v1:','beam-ready-v1:')),false);
            END IF;
            IF NOT coalesce(live=released AND b->>'hash' ~ '^[0-9A-Fa-f]{64}$' AND (prior=released OR verdict=1),false)
                THEN RETURN false; END IF;
            IF verdict=2 THEN RETURN cardinality(survivors)=0; END IF;
        END IF;
        IF cardinality(survivors)=0 THEN RETURN true; END IF; -- completed allocation may consume credit
        s:=survivors[1];
        RETURN coalesce(cardinality(survivors)=1 AND (s->'miner',s->'source',s->'created',s->'networkdifficulty',s->'blockheight')
            IS NOT DISTINCT FROM (b->'miner',b->'source',b->'created',b->'networkdifficulty',b->'blockheight')
            AND (s->>'difficulty')::float8=weight
            AND ((released IS NULL AND audit->>'restored_weight' IS NULL) OR (s->>'sharedifficulty' IS NULL AND s->>'actualdifficulty' IS NULL))
            AND s->>'accountingid' IS NULL AND s->>'accountingrole' IS NULL AND s->>'rewardbasissatoshis' IS NULL,false);
    EXCEPTION WHEN data_exception THEN RETURN false;
    END $valid$;
    REVOKE ALL ON FUNCTION miningcore_beam_control.valid_decision(jsonb,smallint,jsonb,jsonb,jsonb[]) FROM PUBLIC;
    EXECUTE format('GRANT EXECUTE ON FUNCTION miningcore_beam_control.valid_decision(jsonb,smallint,jsonb,jsonb,jsonb[]) TO %I',app);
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
    IF EXISTS(SELECT FROM pg_policy WHERE polrelid='miningcore_beam_control.holds'::regclass
        AND polcmd IN ('r','*') AND NOT polpermissive) THEN
        RAISE EXCEPTION 'Unexpected restrictive Beam hold read policy; review visibility before continuing';
    END IF;
    DROP POLICY IF EXISTS beam_hold_writer ON miningcore_beam_control.holds;
    DROP POLICY IF EXISTS beam_hold_ledger ON miningcore_beam_control.holds;
    CREATE POLICY beam_hold_reader ON miningcore_beam_control.holds FOR SELECT USING (true);
    CREATE POLICY beam_hold_writer ON miningcore_beam_control.holds FOR INSERT WITH CHECK (true);
    CREATE POLICY beam_hold_ledger ON miningcore_beam_control.holds AS RESTRICTIVE FOR INSERT WITH CHECK (
        EXISTS(SELECT FROM miningcore_beam_control.ledgers l WHERE l.ledger=holds.ledger
            AND pg_catalog.has_table_privilege(current_user,l.claims,'INSERT')));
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
        -- An overturned verdict is evidence, not proof that the ledger was
        -- repaired. Keep the remote wallet closed until the operator resolver
        -- verifies the original, repairs the row and records its decision.
        INSERT INTO miningcore_beam_control.holds
            SELECT ledger,poolid,proofkey,claimkey FROM miningcore_beam_control.legacy_archive
            WHERE ledger=ns ON CONFLICT DO NOTHING;
        WITH reviewed AS MATERIALIZED (
            SELECT ledger,poolid,proofkey,claimkey,resolution,original,
                resolutionaudit || CASE WHEN jsonb_typeof(to_jsonb(a)->'binding_review')='object' THEN
                    jsonb_build_object('binding_review',to_jsonb(a)->'binding_review',
                        'blockid',to_jsonb(a)->'binding_review'->'blockid',
                        'previous_marker',to_jsonb(a)->'binding_review'->'previous_marker') ||
                        jsonb_strip_nulls(jsonb_build_object('previous_status',to_jsonb(a)->'binding_review'->'previous_status'))
                        ELSE '{}'::jsonb END ||
                    CASE WHEN jsonb_typeof(to_jsonb(a)->'status_review')='object' AND
                        to_jsonb(a)->'status_review'->>'prior_audit_sha256'=encode(sha256(convert_to(
                            jsonb_build_array(a.resolutionaudit,to_jsonb(a)->'binding_review')::text,'UTF8')),'hex')
                        THEN jsonb_build_object('status_review',to_jsonb(a)->'status_review',
                            'previous_status',to_jsonb(a)->'status_review'->'previous_status') ELSE '{}'::jsonb END AS audit
            FROM miningcore_beam_control.legacy_archive a WHERE ledger=ns),
        imported AS (INSERT INTO miningcore_beam_control.decisions
            SELECT ledger,poolid,proofkey,claimkey,resolution,audit FROM reviewed
            WHERE (original->>0)::smallint=resolution ON CONFLICT DO NOTHING)
        SELECT EXISTS(SELECT FROM reviewed a JOIN miningcore_beam_control.decisions d USING(ledger,poolid,proofkey,claimkey)
            WHERE (a.resolution,a.audit) IS DISTINCT FROM (d.resolution,d.resolutionaudit)) INTO conflict;
        IF conflict THEN RAISE EXCEPTION 'Historical Beam decision conflicts with protected store'; END IF;
    END IF;
END $$;
SELECT pg_catalog.set_config('role',current_setting('miningcore.beam_app'),true),
    pg_catalog.set_config('search_path',current_setting('miningcore.beam_path'),true);
-- Compare untrusted claim rows only as the ledger owner, not the installer.
DO $$ DECLARE
    own oid:='beam_proof_claims'::regclass; peers oid[]; peer_path text; overlap boolean;
BEGIN
    -- Check before backfilling holds: pre-registry claims can be the ONLY
    -- history. Never use an empty protected store as proof a copy is safe.
    IF current_setting('miningcore.new_beam_registration')::boolean THEN
        SELECT array_agg(t.oid ORDER BY t.oid) INTO peers FROM pg_catalog.pg_class t
            WHERE t.relname='beam_proof_claims' AND t.relkind IN ('r','p') AND t.relpersistence<>'t'
              AND t.oid<>own AND NOT EXISTS(SELECT FROM miningcore_beam_control.ledgers l WHERE l.claims=t.oid);
        IF peers IS NOT NULL THEN
            IF cardinality(peers)<>1 OR current_setting('miningcore.reviewed_beam_ledger_pair',true)
                IS DISTINCT FROM own::text||','||peers[1]::text THEN
                RAISE EXCEPTION 'Ambiguous historical Beam ledger copies: verify independent backups before registration' USING ERRCODE='55000';
            END IF;
            -- An explicit physical pair is necessary, never sufficient. Read
            -- only as the restricted ledger role; no invisible/filtered peer.
            SELECT format('%I.%I',n.nspname,t.relname) INTO STRICT peer_path FROM pg_catalog.pg_class t
                JOIN pg_catalog.pg_namespace n ON n.oid=t.relnamespace WHERE t.oid=peers[1] AND t.relkind='r'
                AND NOT t.relrowsecurity AND NOT t.relhassubclass;
            IF EXISTS(SELECT FROM pg_catalog.pg_class WHERE oid=own AND (relkind<>'r' OR relrowsecurity OR relhassubclass)) THEN
                RAISE EXCEPTION 'Reviewed Beam ledger pair requires two unfiltered ordinary claims tables';
            END IF;
            IF to_regclass(peer_path)::oid IS DISTINCT FROM peers[1] THEN RAISE EXCEPTION 'Reviewed Beam peer changed'; END IF;
            EXECUTE format('SELECT NOT EXISTS(SELECT FROM %1$s) OR NOT EXISTS(SELECT FROM %2$s)
                OR EXISTS(SELECT FROM %1$s a JOIN %2$s b USING(poolid,proofkey))',own::regclass,peer_path) INTO overlap;
            IF overlap THEN RAISE EXCEPTION 'Reviewed Beam ledgers lack disjoint positive claim evidence' USING ERRCODE='55000'; END IF;
        END IF;
    END IF;
    IF current_setting('miningcore.new_beam_registration')::boolean AND EXISTS(
        SELECT FROM (SELECT ledger,poolid,proofkey,claimkey FROM miningcore_beam_control.holds
                     UNION ALL SELECT ledger,poolid,proofkey,claimkey FROM miningcore_beam_control.decisions) old
        LEFT JOIN beam_proof_claims c USING(poolid,proofkey,claimkey)
        WHERE (old.ledger=current_schema() AND c.claimkey IS NULL)
           OR (c.claimkey IS NOT NULL AND NOT EXISTS(SELECT FROM miningcore_beam_control.ledgers l WHERE l.ledger=old.ledger))) THEN
        RAISE EXCEPTION 'Historical Beam keys overlap an unregistered ledger; verify original schema identities'
            USING ERRCODE='55000';
    END IF;
END $$;
INSERT INTO miningcore_beam_control.holds(ledger,poolid,proofkey,claimkey)
    SELECT ledger,poolid,proofkey,claimkey FROM miningcore_beam_control.decisions
    WHERE ledger=current_schema() ON CONFLICT DO NOTHING;
INSERT INTO miningcore_beam_control.holds(ledger,poolid,proofkey,claimkey)
    SELECT current_schema(),poolid,proofkey,claimkey FROM beam_proof_claims WHERE outcomes=3 ON CONFLICT DO NOTHING;
DO $$ BEGIN
    IF to_regclass('blocks') IS NOT NULL THEN
        -- Revalidate protected direct decisions as the restricted ledger role.
        -- A correct new binding does not retroactively repair the OLD decision.
        IF EXISTS(SELECT FROM miningcore_beam_control.decisions d
            LEFT JOIN beam_proof_claims c USING(poolid,proofkey,claimkey)
            LEFT JOIN blocks b ON b.poolid=c.poolid AND b.id=c.blockid
            WHERE d.ledger=current_schema() AND NOT miningcore_beam_control.valid_decision(d.resolutionaudit,d.resolution,to_jsonb(b),to_jsonb(c),
            CASE WHEN d.resolution IS NOT NULL THEN ARRAY(SELECT to_jsonb(s) FROM shares s
                WHERE s.poolid=c.poolid AND s.beamproof=c.proofkey LIMIT 2) END)) THEN
            RAISE EXCEPTION 'Stale protected Beam decision: retain audit and reconcile pre-decision backup before activation'
                USING ERRCODE='55000';
        END IF;
        IF EXISTS(SELECT FROM beam_receipt_windows w LEFT JOIN blocks b
            ON b.poolid=w.poolid AND b.blockheight=w.height AND b.status='confirmed'
        WHERE w.allocatedmarker IS NOT NULL GROUP BY w.poolid,w.height,w.allocatedmarker
        HAVING count(b.id)<>1 OR NOT bool_and(w.allocatedmarker=CASE
            WHEN starts_with(b.transactionconfirmationdata,'beam-released-v1:') THEN b.transactionconfirmationdata
            ELSE jsonb_build_array('ordinary-v1',b.id,lower(b.hash),b.transactionconfirmationdata)::text END)) THEN
            RAISE EXCEPTION 'Beam allocation receipt no longer matches the block ledger: reconcile before activation'
                USING ERRCODE='55000';
        END IF;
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
