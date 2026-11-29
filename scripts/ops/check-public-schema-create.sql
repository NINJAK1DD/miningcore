-- Supply expected_database and restricted_role as exact catalog names.
-- Read-only and transaction-neutral: may run inside the provisioning transaction.
-- No object lookup through the application search_path; no role name becomes SQL.
\set ON_ERROR_STOP on
\if :{?restricted_role}
\else
  DO $$ BEGIN RAISE EXCEPTION 'Missing restricted_role; supply the exact intended role and database before provisioning'; END $$;
\endif
\if :{?expected_database}
\else
  DO $$ BEGIN RAISE EXCEPTION 'Missing expected_database; supply the independently verified database name'; END $$;
\endif

WITH target AS (
    SELECT (SELECT oid FROM pg_catalog.pg_roles
            WHERE rolname::pg_catalog.text COLLATE pg_catalog."C" OPERATOR(pg_catalog.=) :'restricted_role') AS role_oid,
           (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname OPERATOR(pg_catalog.=) 'public') AS schema_oid
), reachable AS (
    SELECT r.* FROM target t CROSS JOIN pg_catalog.pg_roles r
    WHERE pg_catalog.pg_has_role(t.role_oid, r.oid,
        CASE WHEN pg_catalog.current_setting('server_version_num')::pg_catalog.int4 OPERATOR(pg_catalog.>=) 160000
             THEN 'SET' ELSE 'MEMBER' END)
), authority AS (
    SELECT CASE WHEN r.rolsuper THEN 'SUPERUSER' WHEN r.rolcreatedb THEN 'CREATEDB'
                WHEN r.rolcreaterole THEN 'CREATEROLE' WHEN r.rolreplication THEN 'REPLICATION'
                WHEN r.rolbypassrls THEN 'BYPASSRLS' ELSE 'ADMIN OPTION' END AS reason, r.oid
    FROM reachable r WHERE r.rolsuper OR r.rolcreatedb OR r.rolcreaterole
       OR r.rolreplication OR r.rolbypassrls OR EXISTS (SELECT FROM pg_catalog.pg_auth_members m
           WHERE m.member OPERATOR(pg_catalog.=) r.oid AND m.admin_option)
)
SELECT pg_catalog.current_database()::pg_catalog.text COLLATE pg_catalog."C" OPERATOR(pg_catalog.=) :'expected_database' AS database_ok,
    pg_catalog.current_setting('server_version_num') AS version,
    t.role_oid IS NOT NULL AS role_found, n.oid IS NOT NULL AS schema_found,
    EXISTS (SELECT FROM reachable r CROSS JOIN pg_catalog.pg_database d
            WHERE d.datname OPERATOR(pg_catalog.=) pg_catalog.current_database()
              AND pg_catalog.pg_has_role(r.oid, d.datdba, 'USAGE')) AS database_owner,
    EXISTS (SELECT FROM pg_catalog.aclexplode(COALESCE(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
            WHERE a.grantee OPERATOR(pg_catalog.=) 0::pg_catalog.oid
              AND a.privilege_type OPERATOR(pg_catalog.=) 'CREATE') AS public_create,
    pg_catalog.has_schema_privilege(t.role_oid, n.oid, 'CREATE')
        OR pg_catalog.pg_has_role(t.role_oid, n.nspowner, 'USAGE') AS role_create,
    EXISTS (SELECT FROM reachable r WHERE pg_catalog.has_schema_privilege(r.oid, n.oid, 'CREATE')
                   OR pg_catalog.pg_has_role(r.oid, n.nspowner, 'USAGE')) AS reachable_create,
    EXISTS (SELECT FROM authority) AS reachable_admin,
    (SELECT reason FROM authority ORDER BY (authority.oid OPERATOR(pg_catalog.=) t.role_oid) DESC,
        reason COLLATE pg_catalog."C" LIMIT 1) AS admin_reason
FROM target t LEFT JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) t.schema_oid
\gset mc_schema_

\if :mc_schema_database_ok
\else
  DO $$ BEGIN RAISE EXCEPTION 'Unexpected database; verify endpoint and expected_database'; END $$;
\endif
\if :mc_schema_role_found
\else
  DO $$ BEGIN RAISE EXCEPTION 'Restricted role not found; verify the database and exact staged role name'; END $$;
\endif
\if :mc_schema_schema_found
\else
  DO $$ BEGIN RAISE EXCEPTION 'Schema public not found; verify the database and review its schema layout'; END $$;
\endif
\if :mc_schema_public_create
  DO $$ BEGIN RAISE EXCEPTION 'PUBLIC has CREATE on schema public; inventory consumers and remediate on a restore before activation'; END $$;
\endif
\if :mc_schema_reachable_admin
  \warn Restricted role administrative authority: :mc_schema_admin_reason
  DO $$ BEGIN RAISE EXCEPTION 'Restricted role has administrative authority directly or via an assumable role'; END $$;
\endif
\if :mc_schema_role_create
  DO $$ BEGIN RAISE EXCEPTION 'Restricted role has effective CREATE or ownership of schema public; review grants, ownership and inherited roles'; END $$;
\endif
\if :mc_schema_database_owner
  DO $$ BEGIN RAISE EXCEPTION 'Restricted role has current database ownership directly or through another role; review database ownership independently of schema public'; END $$;
\endif
\if :mc_schema_reachable_create
  DO $$ BEGIN RAISE EXCEPTION 'Restricted role can assume a role with CREATE or ownership of schema public; review SET ROLE memberships'; END $$;
\endif
\echo Restricted role public-schema CREATE check passed: database :expected_database role :restricted_role server_version_num :mc_schema_version
