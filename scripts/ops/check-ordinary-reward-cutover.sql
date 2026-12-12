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
SELECT blockheight, array_agg(id ORDER BY id) AS conflicting_paid_rows
FROM blocks WHERE poolid=:'pool_id' AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
  AND (status='confirmed' OR (status='quarantined' AND
      (starts_with(transactionconfirmationdata,'merged-conflict:allocated:') OR
       starts_with(transactionconfirmationdata,'merged-conflict:{"previousStatus":"confirmed",'))))
GROUP BY blockheight HAVING count(*)>1;
SELECT :ROW_COUNT = 0 AS unique_credits \gset
SELECT id, blockheight, created, status, type,
       coalesce(to_jsonb(b)->>'ordinaryrewardpolicy','UNKNOWN') AS recorded_terms
FROM blocks b
WHERE poolid=:'pool_id' AND status IN ('pending','quarantined')
  AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
ORDER BY blockheight,id;
SELECT :ROW_COUNT = 0 AS drained \gset
\if :unique_credits
\else
  DO $$ BEGIN RAISE EXCEPTION 'Duplicate custodial credits: reconcile the listed rows and payments before cutover'; END $$;
\endif
\if :drained
  COMMIT;
\else
  DO $$ BEGIN RAISE EXCEPTION 'Unresolved ordinary or merged rewards: drain or reconcile under original terms before cutover'; END $$;
\endif
