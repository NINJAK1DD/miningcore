-- psql -X -v ON_ERROR_STOP=1 -f upgrade-merged-route-control-v2.sql
-- Upgrade a verified v1 or v2 installation, with all writers stopped. Use the
-- original trusted owner and set miningcore.route_runtime_roles in this session.
\set ON_ERROR_STOP on
SELECT 'miningcore_route_control.routes'::regclass;
SET miningcore.upgrade_routes = 'v1-to-v2';
\ir create-merged-route-control.sql
RESET miningcore.upgrade_routes;
-- Report unbound open rounds; a current commission is not historical evidence.
SELECT b.poolid,b.id,b.blockheight,b.status FROM blocks b
JOIN miningcore_route_control.routes r ON r.shares_root='shares'::regclass
 AND b.poolid IN (r.parent,r.auxiliary)
LEFT JOIN miningcore_route_control.rounds a ON a.blocks_root='blocks'::regclass AND a.block_id=b.id
WHERE b.type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
 AND b.status NOT IN ('confirmed','orphaned') AND a.block_id IS NULL ORDER BY b.poolid,b.id;
