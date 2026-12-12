-- One-time, as a trusted DBA on the payout database, never as the runtime login.
-- No automatic adoption of host configuration. Register routes and grant the
-- two reader privileges as described in merged-mining-litecoin-dogecoin.md.
BEGIN;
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
COMMIT;
