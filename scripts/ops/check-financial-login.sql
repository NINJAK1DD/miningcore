-- Final read-only check for dedicated operator and recovery identities. Require
-- a single transaction; never rely on the calling administrator's search path.
\set ON_ERROR_STOP on
SAVEPOINT mc_login_acceptance;
RELEASE SAVEPOINT mc_login_acceptance;
SET LOCAL search_path = pg_catalog, pg_temp;
SELECT oid AS target, rolinherit AS inheriting,
       current_database()::text COLLATE "C" = :'expected_database' AS database_ok
FROM pg_roles WHERE rolname::text COLLATE "C" = :'restricted_role' \gset mc_login_
\if :mc_login_database_ok
\else
  DO $$ BEGIN RAISE EXCEPTION 'Unexpected database in dedicated login acceptance'; END $$;
\endif
\if :mc_login_inheriting
  DO $$ BEGIN RAISE EXCEPTION 'Dedicated login must be NOINHERIT; review memberships and apply ALTER ROLE in the provisioning transaction'; END $$;
\endif
SELECT EXISTS (SELECT FROM pg_auth_members WHERE member=:mc_login_target OR roleid=:mc_login_target) AS membership,
       EXISTS (SELECT FROM pg_shdepend WHERE refclassid='pg_authid'::regclass
          AND refobjid=:mc_login_target AND deptype='o'
          AND dbid=(SELECT oid FROM pg_database WHERE datname=current_database())) AS owns_object,
       EXISTS (SELECT FROM (
           SELECT datacl AS acl FROM pg_database WHERE datname=current_database()
           UNION ALL SELECT nspacl FROM pg_namespace WHERE nspacl IS NOT NULL
           UNION ALL SELECT proacl FROM pg_proc WHERE proacl IS NOT NULL
           UNION ALL SELECT relacl FROM pg_class WHERE relacl IS NOT NULL
           UNION ALL SELECT attacl FROM pg_attribute WHERE attacl IS NOT NULL
       ) objs CROSS JOIN LATERAL aclexplode(objs.acl) a
       WHERE a.grantee=:mc_login_target AND a.is_grantable) AS delegation \gset mc_login_
\if :mc_login_membership
  DO $$ BEGIN RAISE EXCEPTION 'Dedicated login must have no incoming or outgoing role memberships'; END $$;
\endif
\if :mc_login_owns_object
  DO $$ BEGIN RAISE EXCEPTION 'Dedicated login owns objects in this database; inventory and review ownership before activation'; END $$;
\endif
\if :mc_login_delegation
  DO $$ BEGIN RAISE EXCEPTION 'Dedicated login has an object privilege WITH GRANT OPTION; review delegable privileges before activation'; END $$;
\endif
