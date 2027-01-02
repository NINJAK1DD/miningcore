-- Disposable, populated predecessor: one ledger, before schema-name binding.
\ir merged-route-control-v1.sql
BEGIN;
CREATE TABLE miningcore_route_control.binding_v2 (
    singleton boolean PRIMARY KEY CHECK(singleton), shares_root oid NOT NULL, blocks_root oid NOT NULL
);
INSERT INTO miningcore_route_control.binding_v2 VALUES(true,'shares'::regclass,'blocks'::regclass);
CREATE TABLE miningcore_route_control.rounds (
    blocks_root oid NOT NULL, block_id bigint NOT NULL, pool text NOT NULL,
    policy miningcore_route_control.routes NOT NULL, PRIMARY KEY(blocks_root,block_id)
);
CREATE TABLE miningcore_route_control.historical_receipts (
    shares_root oid NOT NULL, origin text NOT NULL, digest text NOT NULL,
    policy miningcore_route_control.routes NOT NULL, PRIMARY KEY(shares_root,origin,digest),
    CHECK ((policy).shares_root=shares_root AND (policy).revision>0)
);
INSERT INTO miningcore_route_control.routes VALUES ('shares'::regclass,'ltc','doge',2,true,'SOLO','PROP');
-- A historical approval must not be regenerated from the current revision.
INSERT INTO miningcore_route_control.historical_receipts
    VALUES('shares'::regclass,'old-sender',repeat('a',64),
           ROW('shares'::regclass,'ltc','doge',1,true,'SOLO','PROP')::miningcore_route_control.routes);
CREATE FUNCTION miningcore_route_control.capture_round() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO miningcore_route_control.rounds
        SELECT TG_RELID, NEW.id, NEW.poolid, r FROM miningcore_route_control.routes r
        WHERE NEW.poolid=r.auxiliary AND NEW.type='auxpow';
    RETURN NULL;
END $$;
CREATE TRIGGER miningcore_capture_merged_round AFTER INSERT ON blocks
    FOR EACH ROW EXECUTE FUNCTION miningcore_route_control.capture_round();
INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,type,created,transactionconfirmationdata)
    VALUES ('doge',42,1,'pending','auxpow',now(),'captured');
COMMIT;
