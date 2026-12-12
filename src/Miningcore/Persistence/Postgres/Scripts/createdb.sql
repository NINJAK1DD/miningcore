SET ROLE miningcore;
-- The caller owns the single installation transaction (psql -1 -f).
SELECT pg_catalog.set_config('miningcore.install_role',current_setting('role'),true),
    pg_catalog.set_config('miningcore.install_path',current_setting('search_path'),true);
DO $$ BEGIN
    IF nullif(current_setting('miningcore.install_path',true),'') IS NULL THEN
        RAISE EXCEPTION 'Install createdb.sql in one transaction (psql -X -v ON_ERROR_STOP=1 -1 -f)';
    END IF;
END $$;

CREATE TABLE shares
(
	poolid TEXT NOT NULL,
	blockheight BIGINT NOT NULL,
	difficulty DOUBLE PRECISION NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	sharedifficulty DOUBLE PRECISION NULL,
	actualdifficulty DOUBLE PRECISION NULL,
	miner TEXT NOT NULL,
	worker TEXT NULL,
	useragent TEXT NULL,
	ipaddress TEXT NOT NULL,
	source TEXT NULL,
	sessionid TEXT NULL,
	accountingid UUID NULL,
	accountingrole SMALLINT NULL,
	rewardbasissatoshis BIGINT NULL,
	created TIMESTAMPTZ NOT NULL,
	CONSTRAINT CK_SHARES_ACCOUNTING_TUPLE CHECK(
		(accountingid IS NULL AND accountingrole IS NULL AND rewardbasissatoshis IS NULL)
		OR (accountingid IS NOT NULL AND accountingrole IN (1, 2, 3)
			AND rewardbasissatoshis > 0))
);

CREATE INDEX IDX_SHARES_POOL_MINER on shares(poolid, miner);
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
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS blockid bigint;
-- Credit belongs to the validated ordinary share, not the block reward.
-- NULL means unknown/legacy, never permission to recreate consumed weight.
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS withheldweight double precision
    CHECK(withheldweight > 0 AND withheldweight < 'Infinity'::double precision);
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS ordinaryposted boolean;
ALTER TABLE beam_proof_claims ADD COLUMN IF NOT EXISTS legacyproof text,
    ADD COLUMN IF NOT EXISTS legacyoriginal text, ADD COLUMN IF NOT EXISTS legacyweighttext text,
    ADD COLUMN IF NOT EXISTS legacysupersession jsonb;
REVOKE ALL ON beam_proof_claims FROM PUBLIC;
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
END $$;
SELECT pg_catalog.set_config('role',current_setting('miningcore.install_role'),true),
    pg_catalog.set_config('search_path',current_setting('miningcore.install_path'),true);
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
CREATE INDEX IDX_SHARES_POOL_CREATED ON shares(poolid, created);
CREATE INDEX idx_shares_pool_height_created ON shares(poolid, blockheight, created);
CREATE INDEX IDX_SHARES_POOL_MINER_DIFFICULTY on shares(poolid, miner, difficulty);
CREATE INDEX IDX_SHARES_POOL_MINER_SHAREDIFFICULTY on shares(poolid, miner, sharedifficulty);
CREATE INDEX IDX_SHARES_POOL_MINER_WORKER_SHAREDIFFICULTY on shares(poolid, miner, worker, sharedifficulty);
CREATE INDEX IDX_SHARES_POOL_MINER_ACTUALDIFFICULTY on shares(poolid, miner, actualdifficulty);
CREATE INDEX IDX_SHARES_POOL_MINER_SESSION_ACTUALDIFFICULTY on shares(poolid,miner,sessionid,actualdifficulty);
CREATE INDEX IDX_SHARES_POOL_MINER_WORKER_SESSION_ACTUALDIFFICULTY on shares(poolid,miner,worker,sessionid,actualdifficulty);
CREATE UNIQUE INDEX IDX_SHARES_POOL_ACCOUNTING ON shares(poolid, accountingid)
    WHERE accountingid IS NOT NULL;
CREATE INDEX IDX_SHARES_ACCOUNTING ON shares(accountingid)
    WHERE accountingid IS NOT NULL;

CREATE TABLE share_accounting_groups
(
	accountingid UUID NOT NULL PRIMARY KEY,
	projectioncount SMALLINT NOT NULL,
	payloadhash CHAR(64) NOT NULL,
	created TIMESTAMPTZ NOT NULL
	,CONSTRAINT CK_SHARE_ACCOUNTING_PROJECTION_COUNT
		CHECK(projectioncount IN (1, 2))
	,CONSTRAINT CK_SHARE_ACCOUNTING_PAYLOAD_HASH
		CHECK(payloadhash ~ '^[0-9A-F]{64}$')
);
CREATE INDEX IDX_SHARE_ACCOUNTING_GROUPS_PRUNE
    ON share_accounting_groups(created, accountingid);

CREATE TABLE share_accounting_prune_state
(
	singletonid SMALLINT NOT NULL PRIMARY KEY,
	cursorcreated TIMESTAMPTZ NULL,
	cursoraccountingid UUID NULL,
	CONSTRAINT CK_SHARE_ACCOUNTING_PRUNE_SINGLETON CHECK(singletonid = 1),
	CONSTRAINT CK_SHARE_ACCOUNTING_PRUNE_CURSOR CHECK(
		(cursorcreated IS NULL AND cursoraccountingid IS NULL)
		OR (cursorcreated IS NOT NULL AND cursoraccountingid IS NOT NULL))
);
INSERT INTO share_accounting_prune_state(singletonid) VALUES(1);

ALTER TABLE shares ADD CONSTRAINT FK_SHARES_ACCOUNTING_GROUP
	FOREIGN KEY(accountingid) REFERENCES share_accounting_groups(accountingid);

CREATE TABLE pps_share_credits
(
	poolid TEXT NOT NULL,
	accountingid UUID NOT NULL,
	address TEXT NOT NULL,
	calculatedamount DECIMAL(38,24) NOT NULL,
	creditedamount DECIMAL(28,12) NOT NULL,
	difficulty DOUBLE PRECISION NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	rewardbasissatoshis BIGINT NOT NULL,
	created TIMESTAMPTZ NOT NULL,
	PRIMARY KEY(poolid, accountingid),
	FOREIGN KEY(accountingid) REFERENCES share_accounting_groups(accountingid),
	CONSTRAINT CK_PPS_CALCULATED_AMOUNT CHECK(calculatedamount > 0),
	CONSTRAINT CK_PPS_CREDITED_AMOUNT CHECK(creditedamount >= 0),
	CONSTRAINT CK_PPS_DIFFICULTY CHECK(difficulty > 0),
	CONSTRAINT CK_PPS_NETWORK_DIFFICULTY CHECK(networkdifficulty > 0),
	CONSTRAINT CK_PPS_REWARD_BASIS CHECK(rewardbasissatoshis > 0)
);
CREATE INDEX IDX_PPS_SHARE_CREDITS_ACCOUNTING
    ON pps_share_credits(accountingid);
CREATE INDEX IDX_PPS_SHARE_CREDITS_CREATED
    ON pps_share_credits(created);

CREATE TABLE pps_credit_remainders
(
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	amount DECIMAL(38,24) NOT NULL,
	updated TIMESTAMPTZ NOT NULL,
	PRIMARY KEY(poolid, address),
	CONSTRAINT CK_PPS_REMAINDER_RANGE
		CHECK(amount >= 0 AND amount < 0.000000000001)
);

CREATE TABLE share_recovery_imports
(
	filehash TEXT NOT NULL PRIMARY KEY,
	filename TEXT NOT NULL,
	recordcount INT NOT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE TABLE blocks
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	blockheight BIGINT NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	status TEXT NOT NULL,
    type TEXT NULL,
    confirmationprogress FLOAT NOT NULL DEFAULT 0,
	effort FLOAT NULL,
        minereffort FLOAT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	miner TEXT NULL,
	reward decimal(28,12) NULL,
    source TEXT NULL,
	hash TEXT NULL,
	created TIMESTAMPTZ NOT NULL,
    settlementmode TEXT NULL,
    grossrewardsatoshis BIGINT NULL,
    directminerrewardsatoshis BIGINT NULL,
    directminerscriptpubkey TEXT NULL,
    directrecipientoutputs JSONB NULL,
    directsettlementlastchecked TIMESTAMPTZ NULL,
    directsubmissionstate TEXT NULL,
    directsubmissionblock TEXT NULL,
    directsubmissionattempts INT NULL,
    directsubmissiondefinitivemisses INT NULL,
    directsubmissionlastattempt TIMESTAMPTZ NULL,
    winningaccountingid UUID NULL,
    mergedsoloentitlement boolean,
    ordinaryrewardpolicy text,
    CONSTRAINT CHK_BLOCKS_BITCOIN_DIRECT_SETTLEMENT CHECK (
        (num_nonnulls(settlementmode, grossrewardsatoshis,
            directminerrewardsatoshis, directminerscriptpubkey,
            directrecipientoutputs, directsubmissionstate,
            directsubmissionblock, directsubmissionattempts,
            directsubmissiondefinitivemisses,
            directsubmissionlastattempt) = 0 AND
            directsettlementlastchecked IS NULL AND
            type IS DISTINCT FROM 'bitcoin-coinbase-direct')
        OR
        (num_nonnulls(settlementmode, grossrewardsatoshis,
            directminerrewardsatoshis, directminerscriptpubkey,
            directrecipientoutputs) = 5 AND
            settlementmode = 'coinbase-direct' AND
            type = 'bitcoin-coinbase-direct' AND
            grossrewardsatoshis > 0 AND
            directminerrewardsatoshis > 0 AND
            directminerrewardsatoshis <= grossrewardsatoshis AND
            directminerscriptpubkey ~ '^[0-9a-f]+$' AND
            length(directminerscriptpubkey) % 2 = 0 AND
            jsonb_typeof(directrecipientoutputs) = 'array' AND
            (
                (directsubmissionstate = 'legacy-observed' AND
                    directsubmissionblock IS NULL AND
                    directsubmissionattempts = 0 AND
                    directsubmissiondefinitivemisses = 0 AND
                    directsubmissionlastattempt IS NULL)
                OR
                (directsubmissionstate IN ('prepared',
                        'submitted-uncertain', 'observed-active', 'rejected',
                        'quarantined') AND
                    directsubmissionblock ~ '^[0-9a-f]+$' AND
                    length(directsubmissionblock) BETWEEN 162 AND 8000000 AND
                    length(directsubmissionblock) % 2 = 0 AND
                    directsubmissionattempts >= 0 AND
                    directsubmissiondefinitivemisses >= 0 AND
                    directsubmissiondefinitivemisses <=
                        directsubmissionattempts AND
                    ((directsubmissionstate = 'prepared' AND
                        directsubmissionattempts = 0 AND
                        directsubmissiondefinitivemisses = 0 AND
                        directsubmissionlastattempt IS NULL AND
                        status = 'pending') OR
                     (directsubmissionstate = 'quarantined' AND
                        status = 'quarantined' AND
                        ((directsubmissionattempts = 0 AND
                          directsubmissionlastattempt IS NULL) OR
                         (directsubmissionattempts > 0 AND
                          directsubmissionlastattempt IS NOT NULL))) OR
                     (directsubmissionstate <> 'prepared' AND
                        directsubmissionstate <> 'quarantined' AND
                        directsubmissionattempts > 0 AND
                        directsubmissionlastattempt IS NOT NULL)) AND
                    (directsubmissionstate <> 'submitted-uncertain' OR
                        status = 'pending') AND
                    (directsubmissionstate <> 'rejected' OR
                        (status = 'orphaned' AND
                         directsubmissiondefinitivemisses >= 3))))
        )
    )
);

CREATE INDEX IDX_BLOCKS_POOL_BLOCK_STATUS on blocks(poolid, blockheight, status);
CREATE INDEX IDX_BLOCKS_POOL_BLOCK_TYPE on blocks(poolid, blockheight, type);
CREATE INDEX idx_blocks_round_settled ON blocks(poolid, created, id)
    WHERE status='confirmed' AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
CREATE INDEX idx_blocks_round_unresolved ON blocks(poolid, created, id)
    WHERE status IN ('pending','quarantined') AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
CREATE UNIQUE INDEX idx_blocks_custodial_credit ON blocks(poolid, blockheight)
    WHERE status='confirmed' AND ordinaryrewardpolicy IS NOT NULL AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
CREATE UNIQUE INDEX IDX_BLOCKS_AUXPOW_POOL_HASH on blocks(poolid, hash) WHERE type = 'auxpow';
CREATE UNIQUE INDEX IDX_BLOCKS_AUXPOW_CLAIM on blocks(poolid, hash, (regexp_replace(transactionconfirmationdata, ':[0-9]+$', ''))) WHERE type = 'auxpow-claim';
CREATE UNIQUE INDEX IDX_BLOCKS_MERGED_PARENT_POOL_HASH on blocks(poolid, hash) WHERE type IN ('merged-parent', 'merged-parent-uncertain');
CREATE UNIQUE INDEX IDX_BLOCKS_BITCOIN_DIRECT_POOL_HASH on blocks(poolid, hash) WHERE type = 'bitcoin-direct';
CREATE UNIQUE INDEX IDX_BLOCKS_BITCOIN_COINBASE_DIRECT_POOL_HASH on blocks(poolid, hash) WHERE type = 'bitcoin-coinbase-direct';
CREATE INDEX IDX_BLOCKS_BITCOIN_DIRECT_RECONCILE ON blocks(
    poolid, directsettlementlastchecked ASC NULLS FIRST, created, id,
    blockheight)
    WHERE status IN ('confirmed', 'orphaned') AND
        type = 'bitcoin-coinbase-direct' AND
        settlementmode = 'coinbase-direct';
CREATE INDEX IDX_BLOCKS_BITCOIN_DIRECT_SUBMISSION ON blocks(poolid, id)
    WHERE status = 'pending' AND type = 'bitcoin-coinbase-direct' AND
        settlementmode = 'coinbase-direct' AND
        directsubmissionstate IN ('prepared', 'submitted-uncertain');

CREATE OR REPLACE FUNCTION guard_bitcoin_direct_block_update()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF OLD.settlementmode = 'coinbase-direct' AND
       current_setting('miningcore.direct_settlement_update', true)
           IS DISTINCT FROM 'on' THEN
        RAISE EXCEPTION USING
            ERRCODE = '55000',
            MESSAGE = 'direct-settlement block updates require a compatible Miningcore binary';
    END IF;

    RETURN NEW;
END;
$$;

CREATE TRIGGER TRG_GUARD_BITCOIN_DIRECT_BLOCK_UPDATE
    BEFORE UPDATE ON blocks
    FOR EACH ROW
    EXECUTE FUNCTION guard_bitcoin_direct_block_update();

CREATE OR REPLACE FUNCTION clear_bitcoin_direct_block_update_guard()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    PERFORM set_config('miningcore.direct_settlement_update', 'off', true);
    RETURN NULL;
END;
$$;

CREATE TRIGGER TRG_CLEAR_BITCOIN_DIRECT_BLOCK_UPDATE_GUARD
    AFTER UPDATE ON blocks
    FOR EACH STATEMENT
    EXECUTE FUNCTION clear_bitcoin_direct_block_update_guard();

CREATE TABLE balances
(
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL,

	primary key(poolid, address)
);

CREATE TABLE balance_changes
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL DEFAULT 0,
	usage TEXT NULL,
    tags text[] NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_BALANCE_CHANGES_POOL_ADDRESS_CREATED on balance_changes(poolid, address, created desc);
CREATE INDEX IDX_BALANCE_CHANGES_POOL_TAGS on balance_changes USING gin (tags);
CREATE INDEX IDX_BALANCE_CHANGES_PPS_CREATED ON balance_changes(created)
    WHERE usage = 'PPS share credit';

CREATE TABLE miner_settings
(
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	paymentthreshold decimal(28,12) NOT NULL,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL,

	primary key(poolid, address)
);

CREATE TABLE payments
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	coin TEXT NOT NULL,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_PAYMENTS_POOL_COIN_WALLET on payments(poolid, coin, address);

CREATE TABLE payment_batches
(
	poolid TEXT NOT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	created TIMESTAMPTZ NOT NULL,

	PRIMARY KEY(poolid, transactionconfirmationdata)
);

CREATE TABLE payout_manager_ownership
(
	id SMALLINT NOT NULL PRIMARY KEY CHECK(id = 1),
	generation BIGINT NOT NULL DEFAULT 0,
	owner_id UUID NULL,
	owner_host TEXT NULL,
	owner_process_id INT NULL,
	acquired TIMESTAMPTZ NULL,
	released TIMESTAMPTZ NULL
);

INSERT INTO payout_manager_ownership(id) VALUES(1);

CREATE TABLE poolstats
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	connectedminers INT NOT NULL DEFAULT 0,
	poolhashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	sharespersecond DOUBLE PRECISION NOT NULL DEFAULT 0,
	networkhashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	networkdifficulty DOUBLE PRECISION NOT NULL DEFAULT 0,
	lastnetworkblocktime TIMESTAMPTZ NULL,
    blockheight BIGINT NOT NULL DEFAULT 0,
    connectedpeers INT NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_POOLSTATS_POOL_CREATED on poolstats(poolid, created);

CREATE TABLE minerstats
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	miner TEXT NOT NULL,
	worker TEXT NOT NULL,
	sessionid TEXT NULL,
	hashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	sharespersecond DOUBLE PRECISION NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_MINERSTATS_POOL_CREATED on minerstats(poolid, created);
CREATE INDEX IDX_MINERSTATS_POOL_MINER_CREATED on minerstats(poolid, miner, created);
CREATE INDEX IDX_MINERSTATS_POOL_MINER_WORKER_CREATED_HASHRATE on minerstats(poolid,miner,worker,created desc,hashrate);
CREATE INDEX IDX_MINERSTATS_POOL_MINER_WORKER_SESSION_CREATED on minerstats(poolid, miner, worker, sessionid, created desc);
CREATE INDEX IDX_MINERSTATS_POOL_MINER_SESSION_CREATED on minerstats(poolid, miner, sessionid, created desc);

-- Apply as the schema owner; grant application SELECT/INSERT/UPDATE/DELETE as for other pool tables.
CREATE TABLE IF NOT EXISTS pearl_candidates (
    poolid TEXT NOT NULL,
    identity TEXT NOT NULL CHECK (identity ~ '^[0-9a-f]{64}$'),
    header BYTEA NOT NULL CHECK (octet_length(header) = 76),
    transactions BYTEA NOT NULL CHECK (octet_length(transactions) BETWEEN 1 AND 4001000),
    proof BYTEA NOT NULL CHECK (octet_length(proof) BETWEEN 1 AND 8388608),
    target BYTEA NOT NULL CHECK (octet_length(target) = 32),
    share TEXT NOT NULL CHECK (octet_length(share) <= 16384),
    block BYTEA CHECK (octet_length(block) BETWEEN 1 AND 4066200),
    blockhash TEXT CHECK (blockhash ~ '^[0-9a-f]{64}$'),
    created TIMESTAMPTZ NOT NULL,
    lastattempt TIMESTAMPTZ,
    PRIMARY KEY (poolid, identity),
    CHECK ((block IS NULL) = (blockhash IS NULL))
);
CREATE INDEX IF NOT EXISTS idx_pearl_candidates_created ON pearl_candidates(created);
ALTER TABLE pearl_candidates ADD COLUMN IF NOT EXISTS lastattempt TIMESTAMPTZ;
ALTER TABLE pearl_candidates ADD COLUMN IF NOT EXISTS retired TIMESTAMPTZ;

CREATE TABLE IF NOT EXISTS pearl_payout_intents (
    poolid TEXT NOT NULL PRIMARY KEY,
    marker TEXT NOT NULL UNIQUE CHECK (length(marker) BETWEEN 60 AND 90),
    recipients TEXT NOT NULL CHECK (octet_length(recipients) BETWEEN 2 AND 131072),
    transactionid TEXT CHECK (transactionid ~ '^[0-9a-f]{64}$'),
    created TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS pearl_payout_holds (
    poolid TEXT NOT NULL,
    blockid BIGINT NOT NULL REFERENCES blocks(id) ON DELETE RESTRICT,
    blockhash TEXT NOT NULL CHECK (blockhash ~ '^[0-9a-f]{64}$'),
    PRIMARY KEY (poolid, blockid)
);

CREATE TABLE IF NOT EXISTS pearl_payout_intent_releases (
    poolid TEXT NOT NULL,
    marker TEXT NOT NULL,
    recipients TEXT NOT NULL,
    created TIMESTAMPTZ NOT NULL,
    released TIMESTAMPTZ NOT NULL DEFAULT now(),
    releasedby TEXT NOT NULL,
    auditsha256 TEXT NOT NULL CHECK (auditsha256 ~ '^[0-9a-f]{64}$'),
    reason TEXT NOT NULL CHECK (length(reason) BETWEEN 16 AND 2048),
    PRIMARY KEY (poolid, marker)
);

-- BEGIN PEARL AUDIT PRIVILEGES
-- Run with a separate administrator login. The pool-table owner is the app role.
DO $$ BEGIN
    PERFORM set_config('search_path', format('%I, pg_catalog', current_schema()), true);
END $$;
SET LOCAL ROLE NONE;
DO $$ DECLARE app_role NAME; admin_role NAME := session_user; grantee NAME; BEGIN
    SELECT pg_get_userbyid(relowner) INTO app_role FROM pg_class WHERE oid='blocks'::regclass;
    IF app_role = admin_role AND NOT EXISTS (
        SELECT 1 FROM pg_roles WHERE rolname=admin_role AND rolsuper) THEN
        RAISE EXCEPTION 'Run the Pearl audit migration as a separate database administrator';
    END IF;
    IF app_role <> admin_role AND pg_has_role(app_role, admin_role, 'MEMBER') THEN
        RAISE EXCEPTION 'The pool role must not inherit the Pearl audit administrator role';
    END IF;
    EXECUTE format('ALTER TABLE pearl_payout_intent_releases OWNER TO %I', admin_role);
    -- Repair historical/default grants, including grants inherited through other roles.
    FOR grantee IN
        SELECT DISTINCT pg_get_userbyid(a.grantee)
        FROM pg_class c, LATERAL aclexplode(c.relacl) a
        WHERE c.oid='pearl_payout_intent_releases'::regclass AND a.grantee<>0
            AND a.grantee<>(SELECT oid FROM pg_roles WHERE rolname=admin_role)
    LOOP
        EXECUTE format('REVOKE ALL ON pearl_payout_intent_releases FROM %I CASCADE', grantee);
    END LOOP;
    REVOKE ALL ON pearl_payout_intent_releases FROM PUBLIC CASCADE;
    EXECUTE format('REVOKE ALL ON pearl_payout_intent_releases FROM %I CASCADE', app_role);
    EXECUTE format('GRANT SELECT ON pearl_payout_intent_releases TO %I', app_role);
END $$;
-- Column-level privileges are independent of table grants.
DO $$ DECLARE entry RECORD; BEGIN
    FOR entry IN
        SELECT DISTINCT at.attname, acl.grantee
        FROM pg_attribute at, LATERAL aclexplode(at.attacl) acl
        WHERE at.attrelid='pearl_payout_intent_releases'::regclass AND at.attnum>0
            AND acl.grantee<>(SELECT oid FROM pg_roles WHERE rolname=session_user)
    LOOP
        EXECUTE format('REVOKE ALL (%I) ON pearl_payout_intent_releases FROM %s CASCADE',
            entry.attname, CASE WHEN entry.grantee=0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(entry.grantee)) END);
    END LOOP;
END $$;
SELECT pg_catalog.set_config('role',current_setting('miningcore.install_role'),true),
    pg_catalog.set_config('search_path',current_setting('miningcore.install_path'),true);
-- END PEARL AUDIT PRIVILEGES

-- Stop payout managers. Run as a separate administrator with the application's search_path.
-- Existing owner markers, payments and audit event identities are preserved.
SET LOCAL ROLE NONE;
DO $migration$
DECLARE
    ownership oid := 'payout_manager_ownership'::regclass;
    ownership_schema name;
    audit_schema name := 'miningcore_audit_' || ownership::text;
    app_role name;
    admin_role name := session_user;
    grantee name;
    entry record;
    signature text;
BEGIN
    SELECT n.nspname, pg_get_userbyid(c.relowner) INTO ownership_schema, app_role
        FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=ownership;
    IF ownership_schema <> current_schema() THEN
        RAISE EXCEPTION 'Set search_path to the ownership schema before migrating payout recovery';
    END IF;
    IF app_role=admin_role AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname=admin_role AND rolsuper)
       OR app_role<>admin_role AND pg_has_role(app_role, admin_role, 'MEMBER') THEN
        RAISE EXCEPTION 'Run as a separate administrator whose role is not inherited by the application';
    END IF;
    -- CREATE INDEX IF NOT EXISTS still requires table ownership when the index exists.
    -- Reruns by the audit owner must work after temporary application membership is revoked.
    IF to_regclass(format('%I.idx_payment_batches_recovery_created', ownership_schema)) IS NULL THEN
        EXECUTE format('CREATE INDEX idx_payment_batches_recovery_created ON %I.payment_batches(created DESC, poolid, transactionconfirmationdata)', ownership_schema);
    END IF;
    IF NOT EXISTS (
        SELECT FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid JOIN pg_am a ON a.oid=c.relam
        WHERE i.indexrelid=to_regclass(format('%I.idx_payment_batches_recovery_created', ownership_schema))
          AND i.indrelid=to_regclass(format('%I.payment_batches', ownership_schema))
          AND a.amname='btree' AND i.indisvalid AND i.indisready
          AND i.indnkeyatts=3 AND i.indnatts=3 AND i.indexprs IS NULL AND i.indpred IS NULL
          AND pg_get_indexdef(i.indexrelid,1,true)='created'
          AND i.indoption[0]=3 AND i.indoption[1]=0 AND i.indoption[2]=0
          AND pg_get_indexdef(i.indexrelid,2,true)='poolid'
          AND pg_get_indexdef(i.indexrelid,3,true)='transactionconfirmationdata') THEN
        RAISE EXCEPTION 'Invalid idx_payment_batches_recovery_created; have an administrator inspect and replace it with the documented three-column B-tree';
    END IF;
    IF EXISTS(SELECT FROM pg_namespace WHERE nspname=audit_schema AND nspowner<>(SELECT oid FROM pg_roles WHERE rolname=admin_role)) THEN
        RAISE EXCEPTION 'Existing audit schema must be owned by this separate administrator';
    END IF;
    IF NOT EXISTS(SELECT FROM pg_namespace WHERE nspname=audit_schema) THEN
        EXECUTE format('CREATE SCHEMA %I AUTHORIZATION %I',audit_schema,admin_role);
    END IF;
    -- Never adopt an application-created lookalike into a SECURITY DEFINER write path.
    IF EXISTS(SELECT FROM pg_class c WHERE c.oid IN (
            to_regclass(format('%I.payout_manager_recovery_events',ownership_schema)),
            to_regclass(format('%I.payout_manager_recovery_events',audit_schema)))
        AND (c.relowner<>(SELECT oid FROM pg_roles WHERE rolname=admin_role) OR c.relkind<>'r' OR c.relrowsecurity)) THEN
        RAISE EXCEPTION 'Existing audit storage must be a plain table owned by this administrator without row security';
    END IF;
    -- Upgrade early recovery builds without deleting or recreating their audit history.
    IF to_regclass(format('%I.payout_manager_recovery_events',ownership_schema)) IS NOT NULL THEN
        IF to_regclass(format('%I.payout_manager_recovery_events',audit_schema)) IS NOT NULL THEN
            RAISE EXCEPTION 'Both legacy and protected audit tables exist; reconcile them before retrying';
        END IF;
        EXECUTE format('ALTER TABLE %I.payout_manager_recovery_events SET SCHEMA %I',ownership_schema,audit_schema);
    END IF;
    EXECUTE format('CREATE TABLE IF NOT EXISTS %I.payout_manager_recovery_events
(
    event_id UUID PRIMARY KEY,
    database_name TEXT NOT NULL,
    database_role TEXT NOT NULL,
    ownership_schema TEXT NOT NULL,
    ownership_relation BIGINT NOT NULL,
    owner_id UUID NOT NULL,
    generation BIGINT NOT NULL,
    owner_host TEXT,
    owner_process_id INT,
    acquired TIMESTAMPTZ,
    released TIMESTAMPTZ NOT NULL,
    releasing_host TEXT NOT NULL,
    releasing_process_id INT NOT NULL,
    incident_reference TEXT NOT NULL CHECK(length(btrim(incident_reference)) BETWEEN 1 AND 200),
    UNIQUE(ownership_relation, owner_id, generation)
);',audit_schema);
    EXECUTE format('ALTER TABLE %I.payout_manager_recovery_events OWNER TO %I',audit_schema,admin_role);
    EXECUTE format($ddl$CREATE OR REPLACE FUNCTION %I.guard_payout_recovery_events() RETURNS trigger
        LANGUAGE plpgsql SET search_path TO pg_catalog, pg_temp AS $body$
        BEGIN RAISE EXCEPTION 'Payout recovery audit events are append-only' USING ERRCODE='55000'; END $body$ $ddl$,audit_schema);
    EXECUTE format('DROP TRIGGER IF EXISTS trg_payout_recovery_events_append_only ON %I.payout_manager_recovery_events',audit_schema);
    EXECUTE format('CREATE TRIGGER trg_payout_recovery_events_append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON %I.payout_manager_recovery_events FOR EACH STATEMENT EXECUTE FUNCTION %I.guard_payout_recovery_events()',audit_schema,audit_schema);
    -- Only typed caller-supplied evidence enters this function. It never executes SQL
    -- against application-owned relations under administrator privileges.
    EXECUTE format($ddl$CREATE OR REPLACE FUNCTION %I.record_payout_recovery(
        event uuid, owner_token uuid, owner_generation bigint, owner_machine text,
        owner_pid integer, owner_acquired timestamptz, owner_released timestamptz,
        releasing_machine text, releasing_pid integer, incident text)
        RETURNS TABLE(event_id uuid, released timestamptz)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, pg_temp AS $body$
        BEGIN
            -- Inspect only catalogs under administrator privileges. The caller must
            -- hold the same exclusive two-integer lock used by guarded recovery.
            IF NOT EXISTS(SELECT FROM pg_catalog.pg_locks
                WHERE locktype='advisory' AND pid=pg_catalog.pg_backend_pid()
                  AND database=(SELECT oid FROM pg_catalog.pg_database WHERE datname=current_database())
                  AND classid=19779 AND objid=5259609 AND objsubid=2
                  AND mode='ExclusiveLock' AND granted) THEN
                RAISE EXCEPTION 'Recovery audit append requires this backend to hold the exclusive payout advisory lock'
                    USING ERRCODE='55000';
            END IF;
            RETURN QUERY INSERT INTO %I.payout_manager_recovery_events AS recorded
                (event_id,database_name,database_role,ownership_schema,ownership_relation,owner_id,
                 generation,owner_host,owner_process_id,acquired,released,releasing_host,releasing_process_id,incident_reference)
            VALUES(event,current_database(),coalesce(nullif(current_setting('role'),'none'),session_user),%L,%s,
                owner_token,owner_generation,owner_machine,owner_pid,owner_acquired,owner_released,
                releasing_machine,releasing_pid,incident)
            RETURNING recorded.event_id,recorded.released;
        END
        $body$ $ddl$,audit_schema,audit_schema,ownership_schema,ownership);
    -- Remove inherited/default ACLs as well as direct grants, including column grants.
    FOR grantee IN SELECT DISTINCT pg_get_userbyid(a.grantee) FROM pg_namespace n,
        LATERAL aclexplode(n.nspacl) a WHERE n.nspname=audit_schema AND a.grantee<>0
        AND a.grantee<>(SELECT oid FROM pg_roles WHERE rolname=admin_role)
    LOOP EXECUTE format('REVOKE ALL ON SCHEMA %I FROM %I CASCADE',audit_schema,grantee); END LOOP;
    EXECUTE format('REVOKE ALL ON SCHEMA %I FROM PUBLIC',audit_schema);
    FOR grantee IN SELECT DISTINCT pg_get_userbyid(a.grantee) FROM pg_class c,
        LATERAL aclexplode(c.relacl) a WHERE c.oid=to_regclass(format('%I.payout_manager_recovery_events',audit_schema))
        AND a.grantee<>0 AND a.grantee<>(SELECT oid FROM pg_roles WHERE rolname=admin_role)
    LOOP EXECUTE format('REVOKE ALL ON %I.payout_manager_recovery_events FROM %I CASCADE',audit_schema,grantee); END LOOP;
    FOR entry IN SELECT at.attname,a.grantee FROM pg_attribute at,LATERAL aclexplode(at.attacl) a
        WHERE at.attrelid=to_regclass(format('%I.payout_manager_recovery_events',audit_schema)) AND at.attnum>0
        AND a.grantee<>(SELECT oid FROM pg_roles WHERE rolname=admin_role)
    LOOP EXECUTE format('REVOKE ALL (%I) ON %I.payout_manager_recovery_events FROM %s CASCADE',entry.attname,audit_schema,
        CASE WHEN entry.grantee=0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(entry.grantee)) END); END LOOP;
    EXECUTE format('REVOKE ALL ON %I.payout_manager_recovery_events FROM PUBLIC',audit_schema);
    FOR entry IN SELECT p.oid::regprocedure AS routine FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=audit_schema
    LOOP
        EXECUTE format('ALTER FUNCTION %s OWNER TO %I',entry.routine,admin_role);
        FOR grantee IN SELECT DISTINCT pg_get_userbyid(a.grantee) FROM pg_proc p,LATERAL aclexplode(p.proacl) a
            WHERE p.oid=entry.routine::oid AND a.grantee<>0 AND a.grantee<>(SELECT oid FROM pg_roles WHERE rolname=admin_role)
        LOOP EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I CASCADE',entry.routine,grantee); END LOOP;
        EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',entry.routine);
    END LOOP;
    -- Retire only administrator-owned historical endpoints with no live ownership
    -- table at their OID. Never read application-owned relations or change history/SELECT.
    -- A different live ownership schema must keep its independent append endpoint.
    FOR entry IN
        SELECT n.nspname, p.oid AS routine_oid, p.proowner
        FROM pg_catalog.pg_namespace n
        JOIN pg_catalog.pg_proc p ON p.pronamespace=n.oid
        JOIN pg_catalog.pg_class history ON history.relnamespace=n.oid
            AND history.relname='payout_manager_recovery_events' AND history.relkind='r'
        WHERE n.nspname ~ '^miningcore_audit_[0-9]+$'
          AND n.nspowner=(SELECT oid FROM pg_catalog.pg_roles WHERE rolname=admin_role)
          AND p.proowner=n.nspowner AND history.relowner=n.nspowner
          AND p.oid=to_regprocedure(format('%I.record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)',n.nspname))
          AND NOT EXISTS(SELECT FROM pg_catalog.pg_class live
              WHERE live.oid::text=substring(n.nspname::text FROM length('miningcore_audit_')+1)
                AND live.relname='payout_manager_ownership' AND live.relkind IN ('r','p'))
    LOOP
        signature := format('%I.record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)',entry.nspname);
        BEGIN
            FOR grantee IN SELECT DISTINCT pg_get_userbyid(a.grantee)
                FROM pg_catalog.pg_proc p,LATERAL aclexplode(p.proacl) a
                WHERE p.oid=entry.routine_oid AND a.grantee<>0 AND a.grantee<>entry.proowner
            LOOP EXECUTE format('REVOKE EXECUTE ON FUNCTION %s FROM %I CASCADE',signature,grantee); END LOOP;
            EXECUTE format('REVOKE EXECUTE ON FUNCTION %s FROM PUBLIC',signature);
            RAISE NOTICE 'Retired obsolete recovery append endpoint: %',signature;
        EXCEPTION WHEN undefined_function OR invalid_schema_name THEN
            -- A concurrent administrator may already have removed the historical endpoint.
            NULL;
        END;
    END LOOP;
    signature := format('%I.record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)',audit_schema);
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO %I',audit_schema,app_role);
    EXECUTE format('GRANT SELECT ON %I.payout_manager_recovery_events TO %I',audit_schema,app_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO %I',signature,app_role);
END $migration$;
SELECT pg_catalog.set_config('role',current_setting('miningcore.install_role'),true),
    pg_catalog.set_config('search_path',current_setting('miningcore.install_path'),true);

-- BEGIN GENERATED PPS ARITHMETIC MIGRATION
-- Source: add_pps_arithmetic_version.sql; run scripts/release/sync-pps-arithmetic-migration.py
-- Stop all share producers/relays and drain recovery journals before upgrading.
-- Additive metadata only: existing amounts, balances, remainders and hashes stay unchanged.
-- The session login is the migration administrator, even when createdb.sql
-- selected the application role. SET LOCAL restores the caller's role at COMMIT.
-- Preserve the target schema before changing the role ($user may otherwise resolve differently).
DO $$ BEGIN
    PERFORM set_config('search_path', format('%I, pg_catalog', current_schema()), true);
END $$;
SET LOCAL ROLE NONE;
-- Check the session login before touching a fresh, partial or existing installation.
DO $$ DECLARE app_role NAME; admin_role NAME := session_user; BEGIN
    SELECT pg_get_userbyid(relowner) INTO app_role FROM pg_class WHERE oid='pps_share_credits'::regclass;
    IF app_role = admin_role AND NOT EXISTS (
        SELECT 1 FROM pg_roles WHERE rolname=admin_role AND rolsuper) THEN
        RAISE EXCEPTION 'Run the PPS arithmetic migration as a separate database administrator';
    END IF;
END $$;
ALTER TABLE pps_share_credits ADD COLUMN IF NOT EXISTS arithmeticversion SMALLINT NOT NULL DEFAULT 0;
-- Repair default drift without rewriting any existing credit or amount.
ALTER TABLE pps_share_credits ALTER COLUMN arithmeticversion SET DEFAULT 0;
DO $$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='pps_share_credits'::regclass AND conname='ck_pps_arithmetic_version') THEN
        ALTER TABLE pps_share_credits ADD CONSTRAINT ck_pps_arithmetic_version CHECK(arithmeticversion IN (0,1));
    END IF;
END $$;
CREATE TABLE IF NOT EXISTS pps_arithmetic_transitions (
    poolid TEXT PRIMARY KEY,
    effectivefrom TIMESTAMPTZ NOT NULL CHECK(isfinite(effectivefrom)),
    version SMALLINT NOT NULL CHECK(version=1)
);
DROP TRIGGER IF EXISTS trg_pps_arithmetic_transition_truncate ON pps_arithmetic_transitions;
CREATE OR REPLACE FUNCTION guard_pps_arithmetic_transition() RETURNS trigger
LANGUAGE plpgsql AS $$ BEGIN
    RAISE EXCEPTION 'PPS arithmetic transitions are immutable; reconcile explicitly';
END $$;
DROP TRIGGER IF EXISTS trg_pps_arithmetic_transition_immutable ON pps_arithmetic_transitions;
CREATE TRIGGER trg_pps_arithmetic_transition_immutable BEFORE UPDATE OR DELETE ON pps_arithmetic_transitions
FOR EACH ROW EXECUTE FUNCTION guard_pps_arithmetic_transition();
CREATE TRIGGER trg_pps_arithmetic_transition_truncate BEFORE TRUNCATE ON pps_arithmetic_transitions
FOR EACH STATEMENT EXECUTE FUNCTION guard_pps_arithmetic_transition();
-- Table grants alone must never bypass administrator activation.
-- Keep direct administrator inserts serialized and checked too.
CREATE OR REPLACE FUNCTION guard_pps_arithmetic_transition_insert() RETURNS trigger
LANGUAGE plpgsql AS $$ BEGIN
    IF current_user<>pg_get_userbyid((SELECT relowner FROM pg_class WHERE oid=TG_RELID)) THEN
        RAISE EXCEPTION 'PPS cutovers require administrator activation' USING ERRCODE='42501';
    END IF;
    LOCK TABLE pps_share_credits IN SHARE ROW EXCLUSIVE MODE;
    IF EXISTS(SELECT 1 FROM pps_share_credits WHERE poolid=NEW.poolid AND created>=NEW.effectivefrom) THEN
        RAISE EXCEPTION 'PPS cutover would relabel existing liabilities';
    END IF;
    RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS trg_pps_arithmetic_transition_insert ON pps_arithmetic_transitions;
CREATE TRIGGER trg_pps_arithmetic_transition_insert BEFORE INSERT ON pps_arithmetic_transitions
FOR EACH ROW EXECUTE FUNCTION guard_pps_arithmetic_transition_insert();
CREATE OR REPLACE FUNCTION guard_pps_arithmetic_credit() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE cutoff TIMESTAMPTZ; expected SMALLINT;
BEGIN
    SELECT effectivefrom INTO cutoff FROM pps_arithmetic_transitions WHERE poolid=NEW.poolid;
    expected := CASE WHEN cutoff IS NOT NULL AND NEW.created>=cutoff THEN 1 ELSE 0 END;
    IF NEW.arithmeticversion<>expected THEN
        RAISE EXCEPTION 'PPS arithmetic version conflicts with durable cutover';
    END IF;
    RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS trg_pps_arithmetic_credit ON pps_share_credits;
CREATE TRIGGER trg_pps_arithmetic_credit BEFORE INSERT ON pps_share_credits
FOR EACH ROW EXECUTE FUNCTION guard_pps_arithmetic_credit();
CREATE OR REPLACE FUNCTION activate_pps_binary64(scope TEXT, cutoff TIMESTAMPTZ) RETURNS void
LANGUAGE plpgsql AS $$
DECLARE previous TIMESTAMPTZ;
BEGIN
    IF scope IS NULL OR scope='' OR cutoff IS NULL OR NOT isfinite(cutoff) THEN
        RAISE EXCEPTION 'PPS cutover needs a scope and finite timestamp';
    END IF;
    -- Serializes activation against all concurrent credit inserts and activations.
    LOCK TABLE pps_share_credits IN SHARE ROW EXCLUSIVE MODE;
    SELECT effectivefrom INTO previous FROM pps_arithmetic_transitions WHERE poolid=scope;
    IF previous IS NOT NULL THEN
        IF previous<>cutoff THEN RAISE EXCEPTION 'PPS cutover already fixed at another boundary'; END IF;
        RETURN;
    END IF;
    IF EXISTS(SELECT 1 FROM pps_share_credits WHERE poolid=scope AND created>=cutoff) THEN
        RAISE EXCEPTION 'PPS cutover would relabel existing liabilities';
    END IF;
    INSERT INTO pps_arithmetic_transitions VALUES(scope,cutoff,1);
END $$;
REVOKE ALL ON FUNCTION activate_pps_binary64(TEXT,TIMESTAMPTZ) FROM PUBLIC;
-- The credit table owner is the application role; the database owner may differ.
-- An application login must never own or activate the administrative boundary.
DO $$ DECLARE app_role NAME; admin_role NAME := session_user; routine TEXT; BEGIN
    SELECT pg_get_userbyid(relowner) INTO app_role FROM pg_class WHERE oid='pps_share_credits'::regclass;
    EXECUTE format('ALTER TABLE pps_arithmetic_transitions OWNER TO %I', admin_role);
    REVOKE ALL ON pps_arithmetic_transitions FROM PUBLIC;
    EXECUTE format('REVOKE ALL ON pps_arithmetic_transitions FROM %I', app_role);
    EXECUTE format('GRANT SELECT ON pps_arithmetic_transitions TO %I', app_role);
    FOREACH routine IN ARRAY ARRAY['guard_pps_arithmetic_transition()', 'guard_pps_arithmetic_transition_insert()', 'guard_pps_arithmetic_credit()',
        'activate_pps_binary64(text,timestamptz)'] LOOP
        EXECUTE format('ALTER FUNCTION %s OWNER TO %I', routine, admin_role);
        EXECUTE format('ALTER FUNCTION %s SET search_path TO pg_catalog, %I, pg_temp', routine, current_schema());
        EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', routine);
        EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I', routine, app_role);
    END LOOP;
END $$;
SELECT pg_catalog.set_config('role',current_setting('miningcore.install_role'),true),
    pg_catalog.set_config('search_path',current_setting('miningcore.install_path'),true);
