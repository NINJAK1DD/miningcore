-- Run against the approved ledger, before migration and again with writers stopped.
\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
\if :{?expected_database}
\else
  \set expected_database ''
\endif
\if :{?pool_id}
\else
  \set pool_id ''
\endif
SELECT current_database() = :'expected_database' AND length(btrim(:'pool_id')) > 0 AS target_ok \gset
\if :target_ok
\else
  DO $$ BEGIN RAISE EXCEPTION 'Check expected_database and specify a nonempty pool_id'; END $$;
\endif
SELECT current_database() AS database, current_schema() AS schema, :'pool_id' AS requested_pool;
SELECT id, blockheight, created, status, type,
       coalesce(to_jsonb(b)->>'ordinaryrewardpolicy','UNKNOWN') AS recorded_terms
FROM blocks b
WHERE poolid=:'pool_id' AND status IN ('pending','quarantined')
  AND (type IS NULL OR type NOT IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim','bitcoin-coinbase-direct'))
ORDER BY blockheight,id;
SELECT :ROW_COUNT = 0 AS drained \gset
\if :drained
  COMMIT;
\else
  DO $$ BEGIN RAISE EXCEPTION 'Unresolved ordinary rewards: drain or reconcile under original terms before cutover'; END $$;
\endif
