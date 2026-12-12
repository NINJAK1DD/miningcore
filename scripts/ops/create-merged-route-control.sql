-- One-time, as a trusted DBA on the payout database, never as the runtime login.
-- No automatic adoption of host configuration. Register routes and grant the
-- two reader privileges as described in merged-mining-litecoin-dogecoin.md.
BEGIN;
-- Resolve the operator-selected ledger before fixing the privileged search path.
SELECT pg_catalog.set_config('miningcore.install_blocks', 'blocks'::regclass::oid::text,true),
       pg_catalog.set_config('miningcore.install_shares', 'shares'::regclass::oid::text,true);
SET LOCAL search_path = pg_catalog, pg_temp;
-- Reuse is opt-in, only for the DBA-owned earlier installer. Never adopt a
-- similarly named runtime-owned object or treat reinstall as a ledger rebind.
DO $$ DECLARE ns oid := to_regnamespace('miningcore_route_control'); BEGIN
 IF ns IS NOT NULL AND (
    NOT COALESCE(current_setting('miningcore.upgrade_routes',true) IN ('v1-to-v2','attach-v3'),false)
    OR (to_regprocedure('miningcore_route_control.registered_v3(oid,oid)') IS NOT NULL) <>
       (current_setting('miningcore.upgrade_routes',true)='attach-v3')
    OR to_regprocedure('miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text)') IS NULL
    OR EXISTS (SELECT FROM pg_namespace n WHERE n.oid=ns AND
       (n.nspowner<>current_user::regrole OR EXISTS (SELECT FROM aclexplode(n.nspacl) a
         WHERE a.privilege_type='CREATE' AND a.grantee<>n.nspowner)))
    OR EXISTS (SELECT FROM pg_class WHERE relnamespace=ns AND relowner<>current_user::regrole)
    OR EXISTS (SELECT FROM pg_proc WHERE pronamespace=ns AND proowner<>current_user::regrole))
 THEN RAISE EXCEPTION 'Existing route control: use the documented upgrade as its original trusted owner; do not reinstall or adopt a restored ledger'; END IF;
END $$;
CREATE SCHEMA IF NOT EXISTS miningcore_route_control;
REVOKE ALL ON SCHEMA miningcore_route_control FROM PUBLIC;
CREATE TABLE IF NOT EXISTS miningcore_route_control.routes (
    shares_root oid NOT NULL,
    parent text NOT NULL CHECK (parent <> ''),
    auxiliary text NOT NULL CHECK (auxiliary <> '' AND auxiliary <> parent),
    revision integer NOT NULL CHECK (revision > 0),
    require_aux_address boolean NOT NULL,
    parent_scheme text NOT NULL,
    auxiliary_scheme text NOT NULL,
    PRIMARY KEY (shares_root,parent),
    UNIQUE (shares_root,auxiliary)
);
REVOKE ALL ON miningcore_route_control.routes FROM PUBLIC;
-- The runtime may verify, but never register, modify or read-lock arbitrary rows.
-- A matching row is held against UPDATE/DELETE through the financial commit.
CREATE OR REPLACE FUNCTION miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text)
RETURNS boolean LANGUAGE sql VOLATILE STRICT SECURITY DEFINER
SET search_path = pg_catalog, pg_temp AS $$
    SELECT EXISTS (SELECT 1 FROM miningcore_route_control.routes
        WHERE shares_root=$1 AND parent=$2 AND auxiliary=$3 AND revision=$4
          AND require_aux_address=$5 AND parent_scheme=$6 AND auxiliary_scheme=$7
        FOR SHARE)
$$;
REVOKE ALL ON FUNCTION miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text) FROM PUBLIC;
CREATE TABLE IF NOT EXISTS miningcore_route_control.rounds (
    blocks_root oid NOT NULL, block_id bigint NOT NULL, pool text NOT NULL,
    policy miningcore_route_control.routes NOT NULL, PRIMARY KEY(blocks_root,block_id)
);
-- Capture the complete policy on the first INSERT, never on a later update/replay.
CREATE TABLE IF NOT EXISTS miningcore_route_control.binding_v2 (
    singleton boolean NOT NULL CHECK(singleton), shares_root oid NOT NULL, blocks_root oid NOT NULL
);
ALTER TABLE miningcore_route_control.binding_v2 DROP CONSTRAINT IF EXISTS binding_v2_pkey,
    ADD COLUMN IF NOT EXISTS shares_schema name, ADD COLUMN IF NOT EXISTS blocks_schema name;
DO $$ DECLARE s oid:=current_setting('miningcore.install_shares')::oid;
    b oid:=current_setting('miningcore.install_blocks')::oid; sn name; bn name;
BEGIN
    SELECT n.nspname INTO STRICT sn FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=s;
    SELECT n.nspname INTO STRICT bn FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=b;
    IF EXISTS(SELECT FROM miningcore_route_control.binding_v2 WHERE shares_schema IS NULL) THEN
        UPDATE miningcore_route_control.binding_v2 SET shares_schema=sn,blocks_schema=bn
            WHERE shares_schema IS NULL AND shares_root=s AND blocks_root=b;
        IF NOT FOUND THEN RAISE EXCEPTION 'Existing ledger binding changed; reconcile the restore before upgrade'; END IF;
    ELSE INSERT INTO miningcore_route_control.binding_v2 VALUES(true,s,b,sn,bn);
    END IF;
END $$;
ALTER TABLE miningcore_route_control.binding_v2 ALTER COLUMN shares_schema SET NOT NULL, ALTER COLUMN blocks_schema SET NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS binding_shares_schema ON miningcore_route_control.binding_v2(shares_schema);
CREATE UNIQUE INDEX IF NOT EXISTS binding_blocks_schema ON miningcore_route_control.binding_v2(blocks_schema);
CREATE UNIQUE INDEX IF NOT EXISTS binding_shares_root ON miningcore_route_control.binding_v2(shares_root);
CREATE UNIQUE INDEX IF NOT EXISTS binding_blocks_root ON miningcore_route_control.binding_v2(blocks_root);
CREATE OR REPLACE FUNCTION miningcore_route_control.capture_round() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE r miningcore_route_control.routes;
BEGIN
    IF NEW.type IS NULL OR NEW.type NOT IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim') THEN RETURN NULL; END IF;
    LOCK TABLE miningcore_route_control.routes IN SHARE MODE;
    IF NOT EXISTS(SELECT FROM miningcore_route_control.binding_v2 WHERE blocks_root=TG_RELID)
    THEN RAISE EXCEPTION 'Merged ledger binding changed; reconcile before recording rounds'; END IF;
    SELECT t.* INTO STRICT r FROM miningcore_route_control.routes t
        JOIN miningcore_route_control.binding_v2 b USING(shares_root)
        WHERE b.blocks_root=TG_RELID AND NEW.poolid IN (t.parent,t.auxiliary);
    INSERT INTO miningcore_route_control.rounds VALUES(TG_RELID,NEW.id,NEW.poolid,r);
    RETURN NULL;
EXCEPTION WHEN no_data_found THEN RETURN NULL; -- genuinely uncommissioned
END $$;
DO $$ BEGIN
    EXECUTE format('DROP TRIGGER IF EXISTS miningcore_capture_merged_round ON %s',current_setting('miningcore.install_blocks')::oid::regclass);
    EXECUTE format('CREATE TRIGGER miningcore_capture_merged_round AFTER INSERT ON %s
        FOR EACH ROW
        EXECUTE FUNCTION miningcore_route_control.capture_round()',
        current_setting('miningcore.install_blocks')::oid::regclass);
END $$;
CREATE OR REPLACE FUNCTION miningcore_route_control.registered_v3(oid,oid) RETURNS boolean
LANGUAGE sql VOLATILE STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
    SELECT EXISTS (SELECT FROM miningcore_route_control.binding_v2 b WHERE b.shares_root=$1 OR b.blocks_root=$2 OR
        b.shares_schema=(SELECT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=$1)
        OR b.blocks_schema=(SELECT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=$2))
        OR EXISTS(SELECT FROM pg_trigger WHERE tgrelid=$2 AND tgfoid='miningcore_route_control.capture_round()'::regprocedure)
$$;
CREATE OR REPLACE FUNCTION miningcore_route_control.ready_v2(oid,oid) RETURNS boolean
LANGUAGE sql VOLATILE STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
    SELECT EXISTS (SELECT FROM miningcore_route_control.binding_v2 b
        JOIN pg_trigger t ON t.tgrelid=b.blocks_root
        WHERE b.shares_root=$1 AND b.blocks_root=$2 AND t.tgname='miningcore_capture_merged_round'
          AND b.shares_schema=(SELECT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=$1)
          AND b.blocks_schema=(SELECT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=$2)
          AND t.tgfoid='miningcore_route_control.capture_round()'::regprocedure
          AND t.tgtype=5 AND t.tgqual IS NULL AND t.tgnargs=0 AND NOT t.tgisinternal AND t.tgconstraint=0
          AND t.tgenabled IN ('O','A') AND current_setting('session_replication_role')<>'replica'
        FOR SHARE OF b)
$$;
CREATE OR REPLACE FUNCTION miningcore_route_control.uncommissioned_v1(oid,text,text) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    -- Absence has no tuple to lock. Prevent a concurrent registration until commit.
    LOCK TABLE miningcore_route_control.routes IN SHARE MODE;
    RETURN NOT EXISTS(SELECT FROM miningcore_route_control.routes WHERE shares_root=$1
        AND (parent IN ($2,$3) OR auxiliary IN ($2,$3)));
END $$;
CREATE OR REPLACE FUNCTION miningcore_route_control.settlement_v1(oid,oid,bigint,text,text) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE r miningcore_route_control.routes;
BEGIN
    IF NOT miningcore_route_control.ready_v2($1,$2) THEN RETURN false; END IF;
    SELECT (a.policy).* INTO r FROM miningcore_route_control.rounds a
        WHERE a.blocks_root=$2 AND a.block_id=$3 AND a.pool=$4;
    IF NOT FOUND THEN RETURN false; END IF;
    RETURN r.shares_root=$1 AND $5=CASE WHEN $4=r.parent THEN r.parent_scheme ELSE r.auxiliary_scheme END
        AND miningcore_route_control.verify_v1($1,r.parent,r.auxiliary,r.revision,r.require_aux_address,r.parent_scheme,r.auxiliary_scheme);
END $$;
CREATE OR REPLACE FUNCTION miningcore_route_control.captured_v3(oid,oid,bigint,text,boolean) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NOT miningcore_route_control.ready_v2($1,$2) THEN RETURN false; END IF;
    IF miningcore_route_control.uncommissioned_v1($1,$4,$4) THEN
        RETURN NOT EXISTS(SELECT FROM miningcore_route_control.rounds WHERE blocks_root=$2 AND block_id=$3);
    END IF;
    RETURN NOT $5 AND EXISTS(SELECT FROM miningcore_route_control.rounds a JOIN miningcore_route_control.routes r
        ON a.policy=r WHERE a.blocks_root=$2 AND a.block_id=$3 AND a.pool=$4 AND r.shares_root=$1 AND $4 IN (r.parent,r.auxiliary));
END $$;
-- Permission is for a specific original record on its original ledger; a file
-- anchor or today's route alone cannot authorize historical financial credit.
CREATE TABLE IF NOT EXISTS miningcore_route_control.historical_receipts (
    shares_root oid NOT NULL, origin text NOT NULL, digest text NOT NULL,
    policy miningcore_route_control.routes NOT NULL, PRIMARY KEY(shares_root,origin,digest),
    CHECK ((policy).shares_root=shares_root AND (policy).revision>0)
);
CREATE OR REPLACE FUNCTION miningcore_route_control.historical_v1(oid,text,text)
RETURNS SETOF miningcore_route_control.routes LANGUAGE sql STRICT SECURITY DEFINER
SET search_path = pg_catalog, pg_temp AS $$
    SELECT (h.policy).* FROM miningcore_route_control.historical_receipts h
    WHERE h.shares_root=$1 AND h.origin=$2 AND h.digest=$3 FOR SHARE OF h
$$;
DO $$ DECLARE s oid:=current_setting('miningcore.install_shares')::oid;
             b oid:=current_setting('miningcore.install_blocks')::oid;
BEGIN
    IF current_setting('miningcore.upgrade_routes',true)='attach-v3' THEN RETURN; END IF;
    IF EXISTS(SELECT FROM miningcore_route_control.routes WHERE shares_root<>s)
        OR EXISTS(SELECT FROM miningcore_route_control.rounds WHERE blocks_root<>b OR (policy).shares_root<>s)
        OR EXISTS(SELECT FROM miningcore_route_control.historical_receipts WHERE shares_root<>s)
    THEN RAISE EXCEPTION 'Stored route control identities differ from this ledger; reconcile the restore first'; END IF;
END $$;
CREATE OR REPLACE FUNCTION miningcore_route_control.pps_retention_v2(oid,oid,text) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE held boolean;
BEGIN
    IF NOT miningcore_route_control.ready_v2($1,$2) THEN RAISE EXCEPTION 'Merged ledger binding changed'; END IF;
    LOCK TABLE miningcore_route_control.routes IN SHARE MODE;
    IF EXISTS(SELECT FROM miningcore_route_control.routes WHERE shares_root=$1 AND
       ((parent=$3 AND parent_scheme<>'PPS') OR (auxiliary=$3 AND auxiliary_scheme<>'PPS')))
    THEN RETURN false; END IF;
    -- A later commission cannot retroactively make an unresolved round PPS.
    EXECUTE format('SELECT EXISTS(SELECT FROM %s b LEFT JOIN miningcore_route_control.rounds r
        ON r.blocks_root=$1 AND r.block_id=b.id AND r.pool=b.poolid WHERE b.poolid=$2
        AND b.type IN (''merged-parent'',''merged-parent-uncertain'',''auxpow'',''auxpow-claim'')
        AND b.status IN (''pending'',''quarantined'') AND b.type IS DISTINCT FROM ''bitcoin-coinbase-direct'' AND
        (CASE WHEN (r.policy).parent=$2 THEN (r.policy).parent_scheme ELSE (r.policy).auxiliary_scheme END) IS DISTINCT FROM ''PPS'')',
        $2::regclass) INTO held USING $2,$3;
    RETURN NOT held;
END $$;
REVOKE ALL ON ALL TABLES IN SCHEMA miningcore_route_control FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA miningcore_route_control FROM PUBLIC;
-- Independent ledgers need only discover whether either of their relations is registered.
GRANT USAGE ON SCHEMA miningcore_route_control TO PUBLIC;
GRANT EXECUTE ON FUNCTION miningcore_route_control.registered_v3(oid,oid) TO PUBLIC;
DO $$ DECLARE roles jsonb:=current_setting('miningcore.route_runtime_roles',true)::jsonb; login text; target oid;
BEGIN
    IF roles IS NULL OR jsonb_typeof(roles)<>'array' OR jsonb_array_length(roles)=0 THEN
        RAISE EXCEPTION 'Set miningcore.route_runtime_roles to the JSON array of actual runtime logins before installation'; END IF;
    FOR login IN SELECT jsonb_array_elements_text(roles) LOOP
        SELECT oid INTO STRICT target FROM pg_roles WHERE rolname=login AND rolcanlogin;
        IF EXISTS(SELECT FROM pg_roles r WHERE pg_has_role(target,r.oid,
            CASE WHEN current_setting('server_version_num')::integer>=160000 THEN 'SET' ELSE 'MEMBER' END)
            AND (r.rolsuper OR r.rolcreaterole OR pg_has_role(r.oid,current_user::regrole,'USAGE')
              OR has_schema_privilege(r.oid,'miningcore_route_control','CREATE')
              OR EXISTS(SELECT FROM pg_class t WHERE t.relnamespace='miningcore_route_control'::regnamespace AND t.relkind='r'
                AND (has_table_privilege(r.oid,t.oid,'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES')
                OR has_any_column_privilege(r.oid,t.oid,'INSERT,UPDATE,REFERENCES'))))) THEN
            RAISE EXCEPTION 'Runtime login % can modify protected merged policy or assume its owner; correct grants before provisioning',login;
        END IF;
    END LOOP;
END $$;
COMMIT;
