# Check restricted roles before provisioning or restoring

An upgrade or logical restore can retain an old grant of `CREATE` on schema `public`
to the pseudo-role `PUBLIC` (all roles). PostgreSQL 15 changed the fresh database
defaults; it did not rewrite every existing ACL. `NOINHERIT` does not opt out of
`PUBLIC`. Schema creation privileges matter even for a login with no table writes:
do not trust a search-path schema in which an untrusted login can create objects.

## Preflight

Keep writers stopped, wallet control paused, and coordinate a maintenance window
without concurrent role, membership, ownership or ACL changes. Verify the server,
database and intended role names independently. For a restore, isolate the destination
from existing logins until acceptance. NOLOGIN prevents new direct connections; it
does not terminate sessions or prevent a member from assuming that role.

Run this **read-only** check as the trusted provisioning administrator once per intended
recovery/operator identity, from the root of the verified source or archive containing
the [preflight](../scripts/ops/check-public-schema-create.sql). Supply the exact catalog
name (case-sensitive, without SQL identifier quotes) and use a protected service entry
or local peer authentication. Do not pass passwords on the command line.

```sh
psql -X -1 -v ON_ERROR_STOP=1 -d "$DATABASE" -v expected_database="$EXPECTED_DATABASE" \
  -v restricted_role="$ROLE" -c 'SET TRANSACTION READ ONLY' \
  -f /opt/miningcore/scripts/ops/check-public-schema-create.sql
```

Use the expected database from trusted inventory, not a query against the connection.
A database mismatch, missing role/schema, PUBLIC grant, effective CREATE/ownership,
assumable creator/owner, or direct/assumable administrative attributes or ADMIN OPTION
stops the check. An inert membership is not itself a schema privilege on PostgreSQL 16+;
the final financial-login acceptance checks require standalone NOINHERIT identities with
no memberships. Run the check **again within the grant transaction**
as shown in the [recovery](database.md#dedicated-recovery-identity-and-permissions) and
[wallet](emergency-wallet-stop.md#coordinated-installation-upgrade-and-rollback) procedures.
Use a trusted administrator search path (pg_catalog first, no writable schemas, pg_temp last)
for privilege administration. The mandatory check covers `public` only. For **each**
custom application or trusted search-path schema, separately check PUBLIC ACLs, effective
CREATE, direct and assumable ownership and who may administer its creator roles. Do not
activate a custom-schema deployment until all pass. Keep the object-specific checks for
ownership, audit and wallet-control functions. A matching database name does not establish
server identity, test credentials or certify all privileges of a login.
For an older archive without the tools, stage the preflight and the
[financial-login acceptance check](../scripts/ops/check-financial-login.sql) from the
same verified revision as the recipes. Use their absolute parent directory as
`operator_sql_dir`. Acceptance is stricter than the public-schema check: the login
must own neither objects in the current database nor cluster-shared objects such as
databases and tablespaces. This does not scan database-local objects in other databases.
The preflight checks ownership of the connected database even when the owner of
`public` is a different role. Acceptance also requires no incoming or outgoing memberships.
Its grant-option scan covers the connected database and its schemas, relations, columns
and functions; it is not a cluster-wide audit of every object class or default privilege.
On PostgreSQL 17+, the role-specific checks also refuse MAINTAIN on protected relations.
If it stops, inventory the underlying ACLs and any grants already delegated to others;
the checks do not remove them. Do not substitute an unchecked success.

For a legacy INHERIT login, review its memberships first and keep the documented
NOINHERIT change inside the grant transaction. A SAVEPOINT error means the file was
not run in a transaction: use the documented `psql -X -1` invocation, not individual
commands. Neither a failed acceptance check nor the preflight is a reason to grant
CONNECT or EXECUTE to PUBLIC.

## If the check stops

1. Keep privileged provisioning and service activation stopped. On a restorable copy,
   inventory schema ownership and privileges (`\dn+ public`), membership chains
   (`\du+` and `pg_catalog.pg_auth_members`), database ownership (including
   `pg_database_owner`), existing objects, and every application, extension installer
   and maintenance job that actually needs to create objects. An ACL is not a consumer
   inventory. Preserve the original ACLs and an independently restorable backup.
   Revocation does **not** remove or authenticate existing objects. Before activation,
   compare objects and owners with a trusted baseline, including functions, procedures,
   operators, types and names resembling `pg_catalog` objects. Inspect definitions,
   dependencies, object grants and default privileges. Investigate unexplained objects
   on an isolated restore; do not automatically drop or re-own them even if the check passes.
2. Only after administrator approval, rehearse a single transaction: grant CREATE
   explicitly to each reviewed identity that needs it, then
   `REVOKE CREATE ON SCHEMA public FROM PUBLIC;`. Do **not** revoke USAGE just to remove
   CREATE. Review direct grants, inherited and assumable roles and ownership separately
   if the login still fails. Do not grant administrator membership or transfer ownership
   to a restricted login. No Miningcore migration or startup path performs this repair.
3. Run the preflight for **both** intended logins before committing the reviewed ACL
   change, and again after commit. Failure in a batch using `-1 -v ON_ERROR_STOP=1`
   rolls back that transaction; inspect committed state before retrying a lost connection.
4. Through each actual restricted login on the intended endpoint, verify
   `SELECT current_database(), session_user, pg_catalog.has_schema_privilege(current_user,'public','CREATE');`
   returns the expected identity and false. Check recovery ownership/history reads and
   append-function permission, wallet state reads and operator function permissions,
   and runtime operations with the runtime login. Exercise real functions on the disposable
   restore, not by releasing ownership or resuming a production wallet just to test access.
   Repeat after restores, role changes and migrations that regrant permissions.

See PostgreSQL's [schema usage patterns](https://www.postgresql.org/docs/current/ddl-schemas.html),
[privilege inquiry functions](https://www.postgresql.org/docs/current/functions-info.html)
and [role membership rules](https://www.postgresql.org/docs/current/role-membership.html).
