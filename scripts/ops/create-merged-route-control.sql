-- One-time, as a trusted DBA on the payout database, never as the runtime login.
-- No automatic adoption of host configuration. Register routes and grant the
-- two reader privileges as described in merged-mining-litecoin-dogecoin.md.
BEGIN;
-- Resolve the operator-selected ledger before fixing the privileged search path.
SELECT pg_catalog.set_config('miningcore.install_blocks', 'blocks'::regclass::oid::text,true),
       pg_catalog.set_config('miningcore.install_shares', 'shares'::regclass::oid::text,true);
SET LOCAL search_path = pg_catalog, pg_temp;
CREATE SCHEMA miningcore_route_control;
REVOKE ALL ON SCHEMA miningcore_route_control FROM PUBLIC;
CREATE TABLE miningcore_route_control.routes (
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
CREATE FUNCTION miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text)
RETURNS boolean LANGUAGE sql VOLATILE STRICT SECURITY DEFINER
SET search_path = pg_catalog, pg_temp AS $$
    SELECT EXISTS (SELECT 1 FROM miningcore_route_control.routes
        WHERE shares_root=$1 AND parent=$2 AND auxiliary=$3 AND revision=$4
          AND require_aux_address=$5 AND parent_scheme=$6 AND auxiliary_scheme=$7
        FOR SHARE)
$$;
REVOKE ALL ON FUNCTION miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text) FROM PUBLIC;
CREATE TABLE miningcore_route_control.rounds (
    blocks_root oid NOT NULL, block_id bigint NOT NULL, pool text NOT NULL,
    policy miningcore_route_control.routes NOT NULL, PRIMARY KEY(blocks_root,block_id)
);
-- Capture the complete policy on the first INSERT, never on a later update/replay.
CREATE FUNCTION miningcore_route_control.capture_round() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE r miningcore_route_control.routes;
BEGIN
    LOCK TABLE miningcore_route_control.routes IN SHARE MODE;
    SELECT t.* INTO STRICT r FROM miningcore_route_control.routes t
        WHERE t.shares_root=TG_ARGV[0]::oid AND NEW.poolid IN (t.parent,t.auxiliary);
    INSERT INTO miningcore_route_control.rounds VALUES(TG_RELID,NEW.id,NEW.poolid,r);
    RETURN NULL;
EXCEPTION WHEN no_data_found THEN RETURN NULL; -- genuinely uncommissioned
END $$;
DO $$ BEGIN
    EXECUTE format('CREATE TRIGGER miningcore_capture_merged_round AFTER INSERT ON %s
        FOR EACH ROW WHEN (NEW.type IN (''merged-parent'',''merged-parent-uncertain'',''auxpow'',''auxpow-claim''))
        EXECUTE FUNCTION miningcore_route_control.capture_round(%L)',
        current_setting('miningcore.install_blocks')::oid::regclass,current_setting('miningcore.install_shares'));
END $$;
CREATE FUNCTION miningcore_route_control.uncommissioned_v1(oid,text,text) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    -- Absence has no tuple to lock. Prevent a concurrent registration until commit.
    LOCK TABLE miningcore_route_control.routes IN SHARE MODE;
    RETURN NOT EXISTS(SELECT FROM miningcore_route_control.routes WHERE shares_root=$1
        AND (parent IN ($2,$3) OR auxiliary IN ($2,$3)));
END $$;
CREATE FUNCTION miningcore_route_control.settlement_v1(oid,oid,bigint,text,text) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE r miningcore_route_control.routes;
BEGIN
    SELECT (a.policy).* INTO r FROM miningcore_route_control.rounds a
        WHERE a.blocks_root=$2 AND a.block_id=$3 AND a.pool=$4;
    IF NOT FOUND THEN RETURN miningcore_route_control.uncommissioned_v1($1,$4,$4); END IF;
    RETURN r.shares_root=$1 AND $5=CASE WHEN $4=r.parent THEN r.parent_scheme ELSE r.auxiliary_scheme END
        AND miningcore_route_control.verify_v1($1,r.parent,r.auxiliary,r.revision,r.require_aux_address,r.parent_scheme,r.auxiliary_scheme);
END $$;
-- Permission is for a specific original record on its original ledger; a file
-- anchor or today's route alone cannot authorize historical financial credit.
CREATE TABLE miningcore_route_control.historical_receipts (
    shares_root oid NOT NULL, origin text NOT NULL, digest text NOT NULL,
    policy miningcore_route_control.routes NOT NULL, PRIMARY KEY(shares_root,origin,digest),
    CHECK ((policy).shares_root=shares_root AND (policy).revision>0)
);
CREATE FUNCTION miningcore_route_control.historical_v1(oid,text,text)
RETURNS SETOF miningcore_route_control.routes LANGUAGE sql STRICT SECURITY DEFINER
SET search_path = pg_catalog, pg_temp AS $$
    SELECT (h.policy).* FROM miningcore_route_control.historical_receipts h
    WHERE h.shares_root=$1 AND h.origin=$2 AND h.digest=$3 FOR SHARE OF h
$$;
REVOKE ALL ON ALL TABLES IN SCHEMA miningcore_route_control FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA miningcore_route_control FROM PUBLIC;
COMMIT;
