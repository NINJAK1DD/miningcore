using System.Data;
using AutoMapper;
using Dapper;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Miningcore.Persistence.Repositories;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class ShareRepository : IShareRepository
{
    public ShareRepository(IMapper mapper)
    {
        this.mapper = mapper;
    }

    private readonly IMapper mapper;

    private sealed class AccountingGroupRow
    {
        public Guid AccountingId { get; set; }
        public short ProjectionCount { get; set; }
        public string PayloadHash { get; set; }
    }

    private sealed class PpsCreditRow
    {
        public string PoolId { get; set; }
        public Guid AccountingId { get; set; }
        public string Address { get; set; }
        public decimal CalculatedAmount { get; set; }
        public short ArithmeticVersion { get; set; }
        public decimal CreditedAmount { get; set; }
        public double Difficulty { get; set; }
        public double NetworkDifficulty { get; set; }
        public long RewardBasisSatoshis { get; set; }
        public DateTime Created { get; set; }
    }

    private sealed class AccountingGroupPruneRow
    {
        public int PrunedRows { get; set; }
        public bool HasMore { get; set; }
        public int CursorRows { get; set; }
    }

    private sealed class AccountingGroupPruneCursor
    {
        public DateTime? CursorCreated { get; set; }
        public Guid? CursorAccountingId { get; set; }
    }

    public Task<bool> HasMatchingPpsArithmeticTransitionAsync(IDbConnection con,
        string poolId, DateTime? activation, CancellationToken ct) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition(@"
            SELECT CASE WHEN @activation::timestamptz IS NULL THEN
                NOT EXISTS(SELECT 1 FROM pps_arithmetic_transitions WHERE poolid=@poolId)
            ELSE
                EXISTS(SELECT 1 FROM pps_arithmetic_transitions
                    WHERE poolid=@poolId AND version=1 AND effectivefrom=@activation)
            END", new { poolId, activation }, cancellationToken: ct));

    public async Task<bool> HasShareAccountingSchemaAsync(IDbConnection con,
        CancellationToken ct)
    {
        const string query = @"WITH required_columns(
                relation_name, column_name, type_name, nullable,
                numeric_precision, numeric_scale) AS (VALUES
                ('shares', 'accountingid', 'uuid', true, NULL::int, NULL::int),
                ('shares', 'accountingrole', 'int2', true, NULL, NULL),
                ('shares', 'rewardbasissatoshis', 'int8', true, NULL, NULL),
                ('share_accounting_groups', 'accountingid', 'uuid', false, NULL, NULL),
                ('share_accounting_groups', 'projectioncount', 'int2', false, NULL, NULL),
                ('share_accounting_groups', 'payloadhash', 'bpchar', false, NULL, NULL),
                ('share_accounting_groups', 'created', 'timestamptz', false, NULL, NULL),
                ('share_accounting_prune_state', 'singletonid', 'int2', false, NULL, NULL),
                ('share_accounting_prune_state', 'cursorcreated', 'timestamptz', true, NULL, NULL),
                ('share_accounting_prune_state', 'cursoraccountingid', 'uuid', true, NULL, NULL),
                ('pps_arithmetic_transitions', 'poolid', 'text', false, NULL, NULL),
                ('pps_arithmetic_transitions', 'effectivefrom', 'timestamptz', false, NULL, NULL),
                ('pps_arithmetic_transitions', 'version', 'int2', false, NULL, NULL),
                ('pps_share_credits', 'poolid', 'text', false, NULL, NULL),
                ('pps_share_credits', 'accountingid', 'uuid', false, NULL, NULL),
                ('pps_share_credits', 'address', 'text', false, NULL, NULL),
                ('pps_share_credits', 'arithmeticversion', 'int2', false, NULL, NULL),
                ('pps_share_credits', 'calculatedamount', 'numeric', false, 38, 24),
                ('pps_share_credits', 'creditedamount', 'numeric', false, 28, 12),
                ('pps_share_credits', 'difficulty', 'float8', false, NULL, NULL),
                ('pps_share_credits', 'networkdifficulty', 'float8', false, NULL, NULL),
                ('pps_share_credits', 'rewardbasissatoshis', 'int8', false, NULL, NULL),
                ('pps_share_credits', 'created', 'timestamptz', false, NULL, NULL),
                ('pps_credit_remainders', 'poolid', 'text', false, NULL, NULL),
                ('pps_credit_remainders', 'address', 'text', false, NULL, NULL),
                ('pps_credit_remainders', 'amount', 'numeric', false, 38, 24),
                ('pps_credit_remainders', 'updated', 'timestamptz', false, NULL, NULL)
            ), missing_columns AS (
                SELECT required.*
                FROM required_columns required
                LEFT JOIN information_schema.columns actual
                  ON actual.table_schema = current_schema()
                 AND actual.table_name = required.relation_name
                 AND actual.column_name = required.column_name
                 AND actual.udt_name = required.type_name
                 AND (actual.is_nullable = 'YES') = required.nullable
                 AND (required.numeric_precision IS NULL OR
                      (actual.numeric_precision = required.numeric_precision AND
                       actual.numeric_scale = required.numeric_scale))
                WHERE actual.column_name IS NULL
            ), arithmetic_constraints AS MATERIALIZED (
                -- Scope before deparsing: another schema may be dropped concurrently.
                SELECT * FROM pg_constraint
                WHERE conrelid IN (to_regclass('pps_arithmetic_transitions'), to_regclass('pps_share_credits'))
            )
            SELECT NOT EXISTS(SELECT 1 FROM missing_columns)
            -- Old writers omit the new column: only a literal zero default is safe.
            AND EXISTS (
                SELECT 1 FROM pg_attribute a JOIN pg_attrdef d
                  ON d.adrelid=a.attrelid AND d.adnum=a.attnum
                WHERE a.attrelid=to_regclass('pps_share_credits') AND a.attname='arithmeticversion'
                  AND NOT a.attisdropped AND a.attgenerated='' AND a.attidentity=''
                  AND regexp_replace(pg_get_expr(d.adbin,d.adrelid,true),
                      '[[:space:]()]', '', 'g') IN ('0', '0::smallint'))
            AND EXISTS (
                SELECT 1 FROM arithmetic_constraints c
                WHERE c.conrelid=to_regclass('pps_arithmetic_transitions')
                  AND c.contype='p' AND c.convalidated AND NOT c.condeferrable
                  AND c.conkey=ARRAY[(SELECT attnum FROM pg_attribute
                      WHERE attrelid=c.conrelid AND attname='poolid')]::smallint[])
            AND NOT EXISTS (
                SELECT 1 FROM (VALUES
                    ('pps_arithmetic_transitions', 'version', 'version=1'),
                    ('pps_arithmetic_transitions', 'effectivefrom', 'isfiniteeffectivefrom'),
                    ('pps_share_credits', 'arithmeticversion', 'arithmeticversion=anyarray[0,1]')
                ) required(relation, column_name, expression)
                WHERE NOT EXISTS (
                    SELECT 1 FROM arithmetic_constraints c
                    WHERE c.conrelid=to_regclass(required.relation) AND c.contype='c'
                      AND c.convalidated AND NOT c.condeferrable
                      AND c.conkey=ARRAY[(SELECT attnum FROM pg_attribute
                          WHERE attrelid=c.conrelid AND attname=required.column_name)]::smallint[]
                      -- Ignore deparser whitespace, redundant parentheses and ANY casing;
                      -- retain every operator, literal and column so weakened checks fail.
                      AND regexp_replace(lower(pg_get_expr(c.conbin,c.conrelid,true)),
                          '[[:space:]()]', '', 'g')=required.expression))
            AND NOT EXISTS (
                SELECT 1 FROM (VALUES
                    ('pps_share_credits', 'trg_pps_arithmetic_credit', 7, 'guard_pps_arithmetic_credit', @creditGuard),
                    ('pps_arithmetic_transitions', 'trg_pps_arithmetic_transition_immutable', 27, 'guard_pps_arithmetic_transition', @transitionGuard),
                    ('pps_arithmetic_transitions', 'trg_pps_arithmetic_transition_insert', 7, 'guard_pps_arithmetic_transition_insert', @transitionInsertGuard),
                    ('pps_arithmetic_transitions', 'trg_pps_arithmetic_transition_truncate', 34, 'guard_pps_arithmetic_transition', @transitionGuard)
                ) required(relation, trigger_name, trigger_type, function_name, body)
                WHERE NOT EXISTS (
                    SELECT 1 FROM pg_trigger t JOIN pg_proc p ON p.oid=t.tgfoid
                    JOIN pg_language l ON l.oid=p.prolang
                    WHERE t.tgrelid=to_regclass(required.relation) AND t.tgname=required.trigger_name
                      AND t.tgenabled='O' AND t.tgtype=required.trigger_type
                      AND NOT t.tgisinternal AND t.tgqual IS NULL AND t.tgnargs=0
                      AND t.tgattr::text='' AND NOT t.tgdeferrable
                      AND p.proname=required.function_name
                      AND p.pronamespace=(SELECT oid FROM pg_namespace WHERE nspname=current_schema())
                      AND p.pronargs=0 AND p.prorettype='trigger'::regtype AND NOT p.prosecdef
                      AND l.lanname='plpgsql'
                      AND p.proconfig=ARRAY[format('search_path=pg_catalog, %I, pg_temp', current_schema())]
                      AND btrim(replace(p.prosrc, chr(13)||chr(10), chr(10)), chr(32)||chr(9)||chr(10)||chr(13))=required.body))
            AND EXISTS (
                SELECT 1 FROM pg_proc p JOIN pg_language l ON l.oid=p.prolang
                WHERE p.oid=to_regprocedure('activate_pps_binary64(text,timestamptz)')
                  AND p.pronamespace=(SELECT oid FROM pg_namespace WHERE nspname=current_schema())
                  AND p.prorettype='void'::regtype AND NOT p.prosecdef AND l.lanname='plpgsql'
                  AND p.proconfig=ARRAY[format('search_path=pg_catalog, %I, pg_temp', current_schema())]
                  AND btrim(replace(p.prosrc, chr(13)||chr(10), chr(10)), chr(32)||chr(9)||chr(10)||chr(13))=@activationBody)
            AND EXISTS (
                SELECT 1 FROM pg_index index_record
                WHERE index_record.indrelid = to_regclass('shares')
                  AND index_record.indisunique
                  AND index_record.indisvalid
                  AND index_record.indisready
                  AND index_record.indnkeyatts = 2
                  AND ARRAY(
                      SELECT attribute.attname::text
                      FROM unnest(index_record.indkey)
                           WITH ORDINALITY key(attnum, position)
                      JOIN pg_attribute attribute
                        ON attribute.attrelid = index_record.indrelid
                       AND attribute.attnum = key.attnum
                      WHERE key.position <= index_record.indnkeyatts
                      ORDER BY key.position) = ARRAY['poolid', 'accountingid']
                  AND pg_get_expr(index_record.indpred,
                      index_record.indrelid) = '(accountingid IS NOT NULL)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('share_accounting_groups')
                  AND contype = 'p' AND convalidated
                  AND pg_get_constraintdef(oid) = 'PRIMARY KEY (accountingid)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND contype = 'p' AND convalidated
                  AND pg_get_constraintdef(oid) =
                      'PRIMARY KEY (poolid, accountingid)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND contype = 'f' AND convalidated
                  AND pg_get_constraintdef(oid) =
                      'FOREIGN KEY (accountingid) REFERENCES share_accounting_groups(accountingid)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_credit_remainders')
                  AND contype = 'p' AND convalidated
                  AND pg_get_constraintdef(oid) =
                      'PRIMARY KEY (poolid, address)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('share_accounting_prune_state')
                  AND contype = 'p' AND convalidated
                  AND pg_get_constraintdef(oid) =
                      'PRIMARY KEY (singletonid)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('share_accounting_groups')
                  AND conname = 'ck_share_accounting_projection_count'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('share_accounting_groups')
                  AND conname = 'ck_share_accounting_payload_hash'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('shares')
                  AND conname = 'ck_shares_accounting_tuple'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('shares')
                  AND conname = 'fk_shares_accounting_group'
                  AND contype = 'f' AND convalidated
                  AND pg_get_constraintdef(oid) =
                      'FOREIGN KEY (accountingid) REFERENCES share_accounting_groups(accountingid)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND conname = 'ck_pps_calculated_amount'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND conname = 'ck_pps_credited_amount'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND conname = 'ck_pps_difficulty'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND conname = 'ck_pps_network_difficulty'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_share_credits')
                  AND conname = 'ck_pps_reward_basis'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('pps_credit_remainders')
                  AND conname = 'ck_pps_remainder_range'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('share_accounting_prune_state')
                  AND conname = 'ck_share_accounting_prune_singleton'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = to_regclass('share_accounting_prune_state')
                  AND conname = 'ck_share_accounting_prune_cursor'
                  AND contype = 'c' AND convalidated)
            AND EXISTS (
                SELECT 1
                FROM pg_class index_relation
                JOIN pg_namespace namespace
                  ON namespace.oid = index_relation.relnamespace
                JOIN pg_am access_method
                  ON access_method.oid = index_relation.relam
                JOIN pg_index index_record
                  ON index_record.indexrelid = index_relation.oid
                WHERE namespace.nspname = current_schema()
                  AND index_relation.relname = 'idx_share_accounting_groups_prune'
                  AND index_record.indrelid =
                      to_regclass('share_accounting_groups')
                  AND access_method.amname = 'btree'
                  AND index_record.indisvalid
                  AND index_record.indisready
                  AND NOT index_record.indisunique
                  AND index_record.indnkeyatts = 2
                  AND index_record.indnatts = 2
                  AND index_record.indexprs IS NULL
                  AND index_record.indpred IS NULL
                  AND ARRAY(
                      SELECT attribute.attname::text
                      FROM unnest(index_record.indkey)
                           WITH ORDINALITY key(attnum, position)
                      JOIN pg_attribute attribute
                        ON attribute.attrelid = index_record.indrelid
                       AND attribute.attnum = key.attnum
                      WHERE key.position <= index_record.indnkeyatts
                      ORDER BY key.position) = ARRAY['created', 'accountingid']
                  AND ARRAY(
                      SELECT option_value::int
                      FROM unnest(index_record.indoption)
                           WITH ORDINALITY sort_option(option_value, position)
                      WHERE sort_option.position <= index_record.indnkeyatts
                      ORDER BY sort_option.position) = ARRAY[0, 0]
                  AND ARRAY(
                      SELECT operator_class.opcname::text
                      FROM unnest(index_record.indclass)
                           WITH ORDINALITY key(operator_class_oid, position)
                      JOIN pg_opclass operator_class
                        ON operator_class.oid = key.operator_class_oid
                      WHERE key.position <= index_record.indnkeyatts
                      ORDER BY key.position) =
                      ARRAY['timestamptz_ops', 'uuid_ops'])
            AND NOT EXISTS (
                SELECT required.name
                FROM (VALUES
                    ('idx_shares_accounting'),
                    ('idx_share_accounting_groups_prune'),
                    ('idx_pps_share_credits_accounting'),
                    ('idx_pps_share_credits_created'),
                    ('idx_balance_changes_pps_created')) AS required(name)
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM pg_class index_relation
                    JOIN pg_namespace namespace
                      ON namespace.oid = index_relation.relnamespace
                    JOIN pg_index index_record
                      ON index_record.indexrelid = index_relation.oid
                    WHERE namespace.nspname = current_schema()
                      AND index_relation.relname = required.name
                      AND index_record.indisvalid
                      AND index_record.indisready))";

        var structureReady = await con.QuerySingleAsync<bool>(
            new CommandDefinition(query, new
            {
                creditGuard = PpsArithmeticSchemaContract.CreditGuard,
                transitionGuard = PpsArithmeticSchemaContract.TransitionGuard,
                transitionInsertGuard = PpsArithmeticSchemaContract.TransitionInsertGuard,
                activationBody = PpsArithmeticSchemaContract.Activation,
            }, cancellationToken: ct));
        if(!structureReady || !await HasPpsArithmeticPrivilegesAsync(con, ct))
            return false;

        // Keep this query separate. Referencing the table directly in the structural query
        // would make a completely missing migration fail during PostgreSQL parse analysis rather
        // than returning the false preflight result expected by startup diagnostics.
        const string pruneStateQuery = @"SELECT EXISTS(
                SELECT 1 FROM share_accounting_prune_state
                WHERE singletonid = 1
                  AND ((cursorcreated IS NULL AND cursoraccountingid IS NULL)
                    OR (cursorcreated IS NOT NULL AND cursoraccountingid IS NOT NULL)))";
        return await con.QuerySingleAsync<bool>(new CommandDefinition(
            pruneStateQuery, cancellationToken: ct));
    }

    private static Task<bool> HasPpsArithmeticPrivilegesAsync(IDbConnection con, CancellationToken ct)
    {
        const string query = @"WITH boundary AS (
                SELECT oid, relowner, relacl FROM pg_class
                WHERE oid=to_regclass('pps_arithmetic_transitions')
            ), routines AS (
                SELECT oid, proowner, proacl FROM pg_proc
                WHERE oid IN (to_regprocedure('guard_pps_arithmetic_credit()'),
                    to_regprocedure('guard_pps_arithmetic_transition()'),
                    to_regprocedure('guard_pps_arithmetic_transition_insert()'),
                    to_regprocedure('activate_pps_binary64(text,timestamptz)'))
            ), runtime_roles AS (
                -- Check the table owner even when preflight runs under an administrator.
                -- Superuser-only fixtures/administrative sessions have no enforceable ACL boundary.
                SELECT oid FROM pg_roles WHERE NOT rolsuper AND
                    (rolname=current_user OR oid=(SELECT relowner FROM pg_class
                        WHERE oid=to_regclass('pps_share_credits')))
            )
            SELECT EXISTS (SELECT 1 FROM boundary)
              AND NOT EXISTS (SELECT 1 FROM routines r CROSS JOIN boundary b WHERE r.proowner<>b.relowner)
              AND NOT EXISTS (
                SELECT 1 FROM boundary b, LATERAL aclexplode(COALESCE(b.relacl,acldefault('r',b.relowner))) acl
                WHERE CASE WHEN acl.grantee=0 THEN true
                    ELSE acl.privilege_type<>'SELECT' AND NOT pg_has_role(acl.grantee,b.relowner,'MEMBER') END)
              AND NOT EXISTS (
                SELECT 1 FROM boundary b JOIN pg_attribute a ON a.attrelid=b.oid,
                    LATERAL aclexplode(a.attacl) acl
                WHERE a.attnum>0 AND NOT a.attisdropped AND
                    CASE WHEN acl.grantee=0 THEN true
                    ELSE acl.privilege_type<>'SELECT' AND NOT pg_has_role(acl.grantee,b.relowner,'MEMBER') END)
              AND NOT EXISTS (
                SELECT 1 FROM routines r, LATERAL aclexplode(COALESCE(r.proacl,acldefault('f',r.proowner))) acl
                WHERE acl.privilege_type='EXECUTE' AND
                    CASE WHEN acl.grantee=0 THEN true
                    ELSE NOT pg_has_role(acl.grantee,r.proowner,'MEMBER') END)
              AND NOT EXISTS (
                SELECT 1 FROM runtime_roles role CROSS JOIN boundary b
                WHERE pg_has_role(role.oid,b.relowner,'MEMBER')
                   OR NOT has_table_privilege(role.oid,b.oid,'SELECT')
                   OR has_table_privilege(role.oid,b.oid,'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                   OR has_any_column_privilege(role.oid,b.oid,'INSERT,UPDATE,REFERENCES')
                   OR EXISTS (SELECT 1 FROM routines r
                       WHERE has_function_privilege(role.oid,r.oid,'EXECUTE')))";

        return con.ExecuteScalarAsync<bool>(new CommandDefinition(query, cancellationToken: ct));
    }

    public async Task<string[]> GetMissingSharePartitionsAsync(IDbConnection con,
        IEnumerable<string> poolIds, CancellationToken ct)
    {
        const string query = @"WITH configured_pool AS (
                SELECT DISTINCT unnest(@poolIds::text[]) AS poolid
            ),
            shares_relation AS (
                SELECT relation.oid, relation.relkind
                FROM pg_class relation
                WHERE relation.oid = to_regclass('shares')
            ),
            partition_bound AS (
                SELECT pg_get_expr(child.relpartbound, child.oid, true) AS expression
                FROM shares_relation parent
                JOIN pg_inherits inheritance
                  ON inheritance.inhparent = parent.oid
                JOIN pg_class child
                  ON child.oid = inheritance.inhrelid
            )
            SELECT configured_pool.poolid
            FROM configured_pool
            WHERE EXISTS (
                    SELECT 1 FROM shares_relation WHERE relkind = 'p')
              AND NOT EXISTS (
                    SELECT 1
                    FROM partition_bound
                    WHERE expression = 'DEFAULT'
                       OR strpos(expression,
                           quote_literal(configured_pool.poolid)) > 0)
            ORDER BY configured_pool.poolid";

        var ids = poolIds?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? Array.Empty<string>();

        if(ids.Length == 0)
            return Array.Empty<string>();

        return (await con.QueryAsync<string>(new CommandDefinition(query,
            new { poolIds = ids }, cancellationToken: ct))).ToArray();
    }

    public Task<bool> HasRecoveryImportSchemaAsync(IDbConnection con,
        CancellationToken ct)
    {
        const string query = @"SELECT EXISTS (
            SELECT 1
            FROM pg_constraint constraint_record
            JOIN pg_class relation
              ON relation.oid = constraint_record.conrelid
            JOIN pg_index index_record
              ON index_record.indexrelid = constraint_record.conindid
            WHERE relation.oid = to_regclass('share_recovery_imports')
              AND pg_catalog.has_any_column_privilege(relation.oid,'UPDATE')
              AND relation.relkind = 'r'
              AND NOT EXISTS(SELECT FROM pg_catalog.pg_inherits WHERE inhparent=relation.oid OR inhrelid=relation.oid)
              AND constraint_record.contype = 'p'
              AND NOT constraint_record.condeferrable
              AND index_record.indisunique
              AND index_record.indisvalid
              AND index_record.indisready
              AND index_record.indimmediate
              AND pg_get_constraintdef(constraint_record.oid) ILIKE
                  'PRIMARY KEY (filehash)%'
              AND EXISTS (
                  SELECT 1 FROM pg_attribute attribute
                  WHERE attribute.attrelid = relation.oid
                    AND attribute.attname = 'filehash'
                    AND attribute.atttypid = 'text'::regtype
                    AND attribute.attnotnull AND NOT attribute.attisdropped)
              AND EXISTS (
                  SELECT 1 FROM pg_attribute attribute
                  WHERE attribute.attrelid = relation.oid
                    AND attribute.attname = 'filename'
                    AND attribute.atttypid = 'text'::regtype
                    AND attribute.attnotnull AND NOT attribute.attisdropped)
              AND EXISTS (
                  SELECT 1 FROM pg_attribute attribute
                  WHERE attribute.attrelid = relation.oid
                    AND attribute.attname = 'recordcount'
                    AND attribute.atttypid = 'integer'::regtype
                    AND attribute.attnotnull AND NOT attribute.attisdropped)
              AND EXISTS (
                  SELECT 1 FROM pg_attribute attribute
                  WHERE attribute.attrelid = relation.oid
                    AND attribute.attname = 'created'
                    AND attribute.atttypid = 'timestamp with time zone'::regtype
                    AND attribute.attnotnull AND NOT attribute.attisdropped)
        )";

        return con.QuerySingleAsync<bool>(new CommandDefinition(query,
            cancellationToken: ct));
    }

    // Both deduplication and permission to retire the file must refer to the
    // manifest belonging to the very same shares table, also on crash resume.
    private const string ManifestLedger = @" FROM pg_catalog.pg_class m
        JOIN pg_catalog.pg_class s ON s.relnamespace=m.relnamespace
        JOIN pg_catalog.pg_namespace n ON n.oid=s.relnamespace
        WHERE m.oid='share_recovery_imports'::regclass AND s.oid='shares'::regclass
        AND m.relkind='r' AND s.relkind IN ('r','p')
        AND (s.relkind='p' OR NOT EXISTS(SELECT FROM pg_catalog.pg_inherits WHERE inhparent=s.oid))
        AND NOT EXISTS(SELECT FROM pg_catalog.pg_inherits WHERE inhparent=m.oid OR inhrelid=m.oid)
        AND NOT row_security_active(m.oid) AND NOT row_security_active(s.oid)";

    private const string RegisteredClaims = @" AND EXISTS(SELECT FROM miningcore_beam_control.ledgers l
        JOIN pg_catalog.pg_class c ON c.oid=l.claims WHERE c.oid=to_regclass('beam_proof_claims')
        AND c.relnamespace=s.relnamespace AND c.relkind='r' AND NOT row_security_active(c.oid))";

    private static string UnixDirectory(IDbConnection con) =>
        PgConnectionFactory.SocketDirectory((NpgsqlConnection) con);

    private static (string Identity,string Filter) RecoveryContract(bool beam,bool legacy)
    {
        if(legacy)
            throw new InvalidDataException("Recovery marker lacks a server-instance witness; preserve the journal and marker for reconciliation");
        var scope=beam ? "beam:" : "shares:";
        var identity=@"(CASE WHEN inet_server_addr() IS NULL THEN CASE WHEN @unixDirectory::text IS NOT NULL
            THEN '"+scope+"unix-live:' END ELSE '"+scope+@"tcp-live:' END)||encode(sha256(convert_to((jsonb_build_array(
            coalesce(to_jsonb(inet_server_addr()),to_jsonb(@unixDirectory::text)),
            current_setting('port'),current_database(),(SELECT oid::text FROM pg_database WHERE datname=current_database()),
            n.oid::text,s.oid::text,m.oid::text"+(beam ? ",to_regclass('beam_proof_claims')::oid::text" : "")+@")
            || jsonb_build_array(extract(epoch FROM pg_catalog.pg_postmaster_start_time())))::text,'UTF8')),'hex')";
        return (identity,beam ? RegisteredClaims : "");
    }

    public async Task<string> GetRecoveryLedgerAsync(IDbConnection con,bool requireBeam,CancellationToken ct,bool legacy=false)
    {
        var (identity,filter)=RecoveryContract(requireBeam,legacy);
        return await con.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT "+identity+ManifestLedger+filter,
            new {unixDirectory=UnixDirectory(con)},cancellationToken:ct)) ??
            throw new InvalidDataException("Cannot prove the recovery ledger identity; preserve source and marker");
    }

    internal static async Task<string> CaptureJournalOriginAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        // A legacy installation might not have a recovery manifest yet. Never
        // substitute a later, possibly redirected checkout for the lease holder.
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT to_regclass('share_recovery_imports') IS NOT NULL AND to_regclass('shares') IS NOT NULL",transaction:tx,cancellationToken:ct)))
            return null;
        var (identity,filter)=RecoveryContract(false,false);
        return await con.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT "+identity+ManifestLedger+filter,
            new {unixDirectory=UnixDirectory(con)},tx,cancellationToken:ct));
    }

    public async Task PinRecoveryLedgerAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct, string ledger)
    {
        var (identity,filter)=RecoveryContract(ledger.StartsWith("beam:",StringComparison.Ordinal),ledger.Length==64);
        var unixDirectory=UnixDirectory(con);
        var witness=await con.QuerySingleOrDefaultAsync<(string Version,long Manifest,long Xid,string Path)>(new CommandDefinition(
            "SELECT "+LedgerNamespaceGuard.VersionSql+@",m.oid::bigint,pg_catalog.pg_current_xact_id()::text::bigint,
            set_config('search_path',format('%I,pg_temp',n.nspname),true)"+ManifestLedger+filter+
            " AND "+identity+"=@ledger", new {ledger,unixDirectory},tx,cancellationToken:ct));
        if(witness.Manifest==0)
            throw new InvalidDataException("Recovery manifest and shares belong to different ledgers; preserve the source");
        LedgerNamespaceGuard.Remember(tx,witness.Version,witness.Xid);
        await con.ExecuteAsync(new CommandDefinition("LOCK TABLE ONLY share_recovery_imports, ONLY shares IN ACCESS SHARE MODE",
            transaction:tx,cancellationToken:ct));
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS(SELECT 1"+ManifestLedger+filter+
            " AND m.oid::bigint=@manifest AND "+identity+"=@ledger)",
            new {manifest=witness.Manifest,ledger,unixDirectory},tx,cancellationToken:ct)))
            throw new InvalidDataException("Recovery manifest identity changed; preserve the source");
    }

    public async Task<bool> TryRegisterRecoveryImportAsync(IDbConnection con,
        IDbTransaction tx, string fileHash, string filename, int recordCount,
        CancellationToken ct, string ledger)
    {
        await PinRecoveryLedgerAsync(con,tx,ct,ledger);
        const string query = @"INSERT INTO share_recovery_imports(
                filehash, filename, recordcount, created)
            VALUES(@fileHash, @filename, @recordCount, now())
            ON CONFLICT(filehash) DO NOTHING";

        return await con.ExecuteAsync(new CommandDefinition(query, new
        {
            fileHash,
            filename,
            recordCount,
        }, tx, cancellationToken: ct)) > 0;
    }

    public Task LockRetirementRoutesAsync(IDbConnection con, IDbTransaction tx) =>
        WalletLedger.LockRetirementRoutesAsync(con,tx);

    public Task<string> GetRecoveryPartitionRouteAsync(IDbConnection con, IDbTransaction tx) =>
        con.QuerySingleAsync<string>("SELECT CASE WHEN relkind='p' THEN "+WalletLedger.RouteVersion+
            " END FROM pg_catalog.pg_class WHERE oid='shares'::regclass",transaction:tx);

    public Task<string> GetRecoveryFinancialRelationsAsync(IDbConnection con,IDbTransaction tx,char scope) =>
        scope=='m' ? WalletLedger.MergedApprovalAsync(con,tx,default) :
        scope=='b' ? WalletLedger.BeamReservationRelationsAsync(con,tx,true) :
            WalletLedger.JournalRelationsAsync(con,tx,Mining.RecoveryJournalOrigins.WalletScope(scope));

    public async Task LockRecoveryManifestAsync(IDbConnection con, IDbTransaction tx, string fileHash, string filename, int recordCount)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if(!await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM ONLY share_recovery_imports
            WHERE filehash=@fileHash AND filename=@filename AND recordcount=@recordCount FOR SHARE)",
            new {fileHash,filename,recordCount},tx))
            throw new InvalidDataException("PostgreSQL cannot prove the committed recovery import; preserve the source and marker");
    }

    public async Task<bool> HasMatchingRecoveryImportAsync(IDbConnection con,
        string fileHash, string filename, int recordCount,
        CancellationToken ct, string ledger)
    {
        var (identity,filter)=RecoveryContract(ledger.StartsWith("beam:",StringComparison.Ordinal),ledger.Length==64);
        var query = @"SELECT EXISTS (
            SELECT 1
            FROM ONLY share_recovery_imports
            WHERE filehash = @fileHash
              AND filename = @filename
              AND recordcount = @recordCount) AND EXISTS(SELECT 1"+ManifestLedger+filter+
              " AND "+identity+"=@ledger)";

        return await con.QuerySingleAsync<bool>(new CommandDefinition(query, new
        {
            ledger,unixDirectory=UnixDirectory(con),fileHash,
            filename,
            recordCount,
        }, cancellationToken: ct));
    }

    public async Task BatchInsertAsync(IDbConnection con, IDbTransaction tx, IEnumerable<Share> shares, CancellationToken ct)
    {
        // NOTE: Even though the tx parameter is completely ignored here,
        // the COPY command still honors a current ambient transaction

        var pgCon = (NpgsqlConnection) con;

        var beam = shares.Any(s => s.BeamProof != null);
        var query = @"COPY shares (poolid, blockheight, difficulty,
            networkdifficulty, sharedifficulty, actualdifficulty, miner, worker, useragent, ipaddress, source, sessionid,
            created" + (beam ? ", beamproof" : "") + ") FROM STDIN (FORMAT BINARY)";

        await using(var writer = await pgCon.BeginBinaryImportAsync(query, ct))
        {
            foreach(var share in shares)
            {
                if(share.AccountingId.HasValue || share.AccountingRole.HasValue ||
                   share.RewardBasisSatoshis.HasValue)
                    throw new InvalidDataException(
                        "Ordinary share COPY must not receive accounting projections");

                await writer.StartRowAsync(ct);

                await writer.WriteAsync(share.PoolId, ct);
                await writer.WriteAsync((long) share.BlockHeight, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(share.Difficulty, NpgsqlDbType.Double, ct);
                await writer.WriteAsync(share.NetworkDifficulty, NpgsqlDbType.Double, ct);

                if(share.ShareDifficulty.HasValue)
                    await writer.WriteAsync(share.ShareDifficulty.Value, NpgsqlDbType.Double, ct);
                else
                    await writer.WriteNullAsync(ct);

                if(share.ActualDifficulty.HasValue)
                    await writer.WriteAsync(share.ActualDifficulty.Value, NpgsqlDbType.Double, ct);
                else
                    await writer.WriteNullAsync(ct);

                await writer.WriteAsync(share.Miner, ct);

                if(string.IsNullOrEmpty(share.Worker))
                    await writer.WriteNullAsync(ct);
                else
                    await writer.WriteAsync(share.Worker, ct);

                if(string.IsNullOrEmpty(share.UserAgent))
                    await writer.WriteNullAsync(ct);
                else
                    await writer.WriteAsync(share.UserAgent, ct);

                await writer.WriteAsync(share.IpAddress, ct);

                if(string.IsNullOrEmpty(share.Source))
                    await writer.WriteNullAsync(ct);
                else
                    await writer.WriteAsync(share.Source, ct);

                if(string.IsNullOrEmpty(share.SessionId))
                    await writer.WriteNullAsync(ct);
                else
                    await writer.WriteAsync(share.SessionId, ct);

                await writer.WriteAsync(share.Created, NpgsqlDbType.TimestampTz, ct);
                if(beam)
                {
                    if(share.BeamProof == null) await writer.WriteNullAsync(ct);
                    else await writer.WriteAsync(share.BeamProof, ct);
                }
            }

            await writer.CompleteAsync(ct);
        }
    }

    public async Task<ShareAccountingInsertResult> InsertAccountingBatchAsync(
        IDbConnection con, IDbTransaction tx, ShareAccountingBatch batch,
        CancellationToken ct)
    {
        var results = await InsertAccountingBatchesAsync(con, tx,
            new[] { batch }, ct);
        return results[0];
    }

    public async Task<ShareAccountingInsertResult[]> InsertAccountingBatchesAsync(
        IDbConnection con, IDbTransaction tx,
        IReadOnlyList<ShareAccountingBatch> batches, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batches);
        if(batches.Count == 0)
            return Array.Empty<ShareAccountingInsertResult>();

        foreach(var batch in batches)
            ValidateAccountingBatch(batch);

        var groups = batches.GroupBy(x => x.AccountingId).ToArray();
        if(groups.Any(g => g.Skip(1).Any(x => !Mining.ShareAccounting.MatchesPayloadHash(x,g.First().PayloadHash) ||
            !x.Shares.SequenceEqual(g.First().Shares) || !x.PpsCredits.SequenceEqual(g.First().PpsCredits))))
            throw new InvalidDataException("Conflicting payloads for one share-accounting id");
        // Keep the original result order and manifest count. Register each unique
        // liability once, just as when identical receipts fall in different chunks.
        var unique = groups.Select(g => g.First()).ToArray();

        const string register = @"INSERT INTO share_accounting_groups(
                accountingid, projectioncount, payloadhash, created)
            SELECT accountingid, projectioncount, payloadhash, created
            FROM unnest(@AccountingIds::uuid[],
                @ProjectionCounts::smallint[], @PayloadHashes::text[],
                @CreatedValues::timestamptz[], @ReceiptCutoffs::timestamptz[])
                AS candidate(accountingid, projectioncount, payloadhash, created,
                    receiptcutoff)
            WHERE created >= receiptcutoff
            ON CONFLICT(accountingid) DO NOTHING
            RETURNING accountingid";
        var insertedIds = (await con.QueryAsync<Guid>(new CommandDefinition(
            register, new
            {
                AccountingIds = unique.Select(x => x.AccountingId).ToArray(),
                ProjectionCounts = unique.Select(x =>
                    checked((short) x.Shares.Length)).ToArray(),
                PayloadHashes = unique.Select(x => x.PayloadHash).ToArray(),
                CreatedValues = unique.Select(x => x.Created).ToArray(),
                ReceiptCutoffs = unique.Select(x =>
                    x.NewReceiptNotBefore).ToArray(),
            }, tx, cancellationToken: ct))).ToHashSet();

        await VerifyCommittedAccountingBatchesAsync(con, tx,
            unique.Where(x => !insertedIds.Contains(x.AccountingId)).ToArray(), ct);

        var insertedBatches = unique.Where(x => insertedIds.Contains(
                x.AccountingId)).ToArray();
        if(insertedBatches.Length > 0)
        {
            await InsertAccountingSharesAsync(con, tx, insertedBatches, ct);
            await InsertPpsCreditsAsync(con, tx, insertedBatches, ct);
        }

        return batches.Select(x => insertedIds.Remove(x.AccountingId)
            ? ShareAccountingInsertResult.Inserted
            : ShareAccountingInsertResult.AlreadyCommitted).ToArray();
    }

    private static void ValidateAccountingBatch(ShareAccountingBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if(batch.AccountingId == Guid.Empty ||
           batch.Shares is not { Length: 1 or 2 } ||
           batch.PpsCredits == null || batch.PayloadHash?.Length != 64 ||
           !batch.PayloadHash.All(x => x is >= '0' and <= '9' or >= 'A' and <= 'F') ||
           batch.Shares.Any(x => x == null || x.BlockHeight > long.MaxValue) ||
           batch.Created.Kind != DateTimeKind.Utc ||
           (batch.NewReceiptNotBefore != DateTime.MinValue &&
               batch.NewReceiptNotBefore.Kind != DateTimeKind.Utc) ||
           batch.PpsCredits.Any(x => x == null ||
               x.AccountingId != batch.AccountingId || x.ArithmeticVersion is not (0 or 1) ||
               string.IsNullOrWhiteSpace(x.PoolId) ||
               string.IsNullOrWhiteSpace(x.Address) || x.CalculatedAmount <= 0 ||
               !double.IsFinite(x.Difficulty) || x.Difficulty <= 0 ||
               !double.IsFinite(x.NetworkDifficulty) || x.NetworkDifficulty <= 0 ||
               x.RewardBasisSatoshis <= 0))
            throw new InvalidDataException("Malformed share-accounting batch");
    }

    private static async Task InsertAccountingSharesAsync(IDbConnection con,
        IDbTransaction tx, IReadOnlyList<ShareAccountingBatch> batches,
        CancellationToken ct)
    {
        var shares = batches.SelectMany(x => x.Shares).ToArray();
        const string query = @"INSERT INTO shares(poolid, blockheight,
                difficulty, networkdifficulty, sharedifficulty, actualdifficulty,
                miner, worker, useragent, ipaddress, source, sessionid,
                accountingid, accountingrole, rewardbasissatoshis, created)
            SELECT * FROM unnest(@PoolIds::text[], @BlockHeights::bigint[],
                @Difficulties::double precision[],
                @NetworkDifficulties::double precision[],
                @ShareDifficulties::double precision[],
                @ActualDifficulties::double precision[], @Miners::text[],
                @Workers::text[], @UserAgents::text[], @IpAddresses::text[],
                @Sources::text[], @SessionIds::text[], @AccountingIds::uuid[],
                @AccountingRoles::smallint[], @RewardBases::bigint[],
                @CreatedValues::timestamptz[])";
        await con.ExecuteAsync(new CommandDefinition(query, new
        {
            PoolIds = shares.Select(x => x.PoolId).ToArray(),
            BlockHeights = shares.Select(x => checked((long) x.BlockHeight)).ToArray(),
            Difficulties = shares.Select(x => x.Difficulty).ToArray(),
            NetworkDifficulties = shares.Select(x => x.NetworkDifficulty).ToArray(),
            ShareDifficulties = shares.Select(x => x.ShareDifficulty).ToArray(),
            ActualDifficulties = shares.Select(x => x.ActualDifficulty).ToArray(),
            Miners = shares.Select(x => x.Miner).ToArray(),
            Workers = shares.Select(x => x.Worker).ToArray(),
            UserAgents = shares.Select(x => x.UserAgent).ToArray(),
            IpAddresses = shares.Select(x => x.IpAddress).ToArray(),
            Sources = shares.Select(x => x.Source).ToArray(),
            SessionIds = shares.Select(x => x.SessionId).ToArray(),
            AccountingIds = shares.Select(x => x.AccountingId.Value).ToArray(),
            AccountingRoles = shares.Select(x => x.AccountingRole.Value).ToArray(),
            RewardBases = shares.Select(x => x.RewardBasisSatoshis.Value).ToArray(),
            CreatedValues = shares.Select(x => x.Created).ToArray(),
        }, tx, cancellationToken: ct));
    }

    private static async Task InsertPpsCreditsAsync(IDbConnection con,
        IDbTransaction tx, IReadOnlyList<ShareAccountingBatch> batches,
        CancellationToken ct)
    {
        var credits = batches.SelectMany(x => x.PpsCredits)
            .OrderBy(x => x.PoolId, StringComparer.Ordinal)
            .ThenBy(x => x.Address, StringComparer.Ordinal)
            .ThenBy(x => x.Created)
            .ThenBy(x => x.AccountingId)
            .ToArray();
        if(credits.Length == 0)
            return;

        const string seed = @"INSERT INTO pps_credit_remainders(
                poolid, address, amount, updated)
            SELECT poolid, address, 0, created
            FROM (SELECT poolid, address, min(created) AS created
                FROM unnest(@PoolIds::text[], @Addresses::text[],
                    @CreatedValues::timestamptz[])
                    AS input(poolid, address, created)
                GROUP BY poolid, address) recipients
            ORDER BY poolid, address
            ON CONFLICT(poolid, address) DO NOTHING";
        await con.ExecuteAsync(new CommandDefinition(seed, new
        {
            PoolIds = credits.Select(x => x.PoolId).ToArray(),
            Addresses = credits.Select(x => x.Address).ToArray(),
            CreatedValues = credits.Select(x => x.Created).ToArray(),
        }, tx, cancellationToken: ct));

        // Lock recipients in one stable order. This prevents deadlocks between recorder batches
        // while reducing the normal 250-share path to a bounded number of database round trips.
        const string lockRemainders = @"WITH recipients AS MATERIALIZED (
                SELECT DISTINCT poolid, address
                FROM unnest(@PoolIds::text[], @Addresses::text[])
                    AS input(poolid, address)
            )
            SELECT remainder.poolid
            FROM pps_credit_remainders remainder
            JOIN recipients USING(poolid, address)
            ORDER BY remainder.poolid, remainder.address
            FOR UPDATE OF remainder";
        var lockedRecipients = (await con.QueryAsync<string>(new CommandDefinition(lockRemainders,
            new
            {
                PoolIds = credits.Select(x => x.PoolId).ToArray(),
                Addresses = credits.Select(x => x.Address).ToArray(),
            }, tx, cancellationToken: ct))).AsList();
        var recipientCount = credits.Select(x => (x.PoolId, x.Address))
            .Distinct().Count();
        if(lockedRecipients.Count != recipientCount)
            throw new InvalidDataException(
                "PPS remainder locking did not cover every credit recipient");

        const string apply = @"WITH input AS (
                SELECT *
                FROM unnest(@PoolIds::text[], @AccountingIds::uuid[],
                    @Addresses::text[], @CalculatedAmounts::numeric[],
                    @Difficulties::double precision[],
                    @NetworkDifficulties::double precision[],
                    @RewardBases::bigint[], @CreatedValues::timestamptz[], @ArithmeticVersions::smallint[])
                AS value(poolid, accountingid, address, calculatedamount,
                    difficulty, networkdifficulty, rewardbasissatoshis, created, arithmeticversion)
            ), running AS (
                SELECT input.*, remainder.amount +
                        sum(calculatedamount) OVER recipient_window AS accumulated,
                    remainder.amount + COALESCE(sum(calculatedamount) OVER (
                        PARTITION BY input.poolid, input.address
                        ORDER BY input.created, input.accountingid
                        ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0)
                        AS previous
                FROM input
                JOIN pps_credit_remainders remainder USING(poolid, address)
                WINDOW recipient_window AS (PARTITION BY input.poolid, input.address
                    ORDER BY input.created, input.accountingid
                    ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW)
            ), calculated AS (
                SELECT running.*,
                    trunc(accumulated, 12) - trunc(previous, 12) AS creditedamount
                FROM running
            ), inserted_credits AS (
                INSERT INTO pps_share_credits(poolid, accountingid, address,
                    calculatedamount, creditedamount, difficulty,
                    networkdifficulty, rewardbasissatoshis, created, arithmeticversion)
                SELECT poolid, accountingid, address, calculatedamount,
                    creditedamount, difficulty, networkdifficulty,
                    rewardbasissatoshis, created, arithmeticversion
                FROM calculated
                RETURNING *
            ), inserted_changes AS (
                INSERT INTO balance_changes(poolid, address, amount, usage,
                    tags, created)
                SELECT poolid, address, creditedamount, 'PPS share credit',
                    ARRAY['pps', 'pps-share:' || replace(accountingid::text, '-', '')],
                    created
                FROM inserted_credits WHERE creditedamount > 0
                RETURNING poolid, address, amount, created
            ), balance_totals AS (
                SELECT poolid, address, sum(amount) AS amount,
                    min(created) AS created, max(created) AS updated
                FROM inserted_changes GROUP BY poolid, address
            ), updated_balances AS (
                INSERT INTO balances(poolid, address, amount, created, updated)
                SELECT poolid, address, amount, created, updated
                FROM balance_totals ORDER BY poolid, address
                ON CONFLICT(poolid, address) DO UPDATE
                SET amount = balances.amount + EXCLUDED.amount,
                    updated = EXCLUDED.updated
                RETURNING poolid
            ), final_remainders AS (
                SELECT poolid, address,
                    max(accumulated) - trunc(max(accumulated), 12) AS amount,
                    max(created) AS updated
                FROM running GROUP BY poolid, address
            ), updated_remainders AS (
                UPDATE pps_credit_remainders remainder
                SET amount = final.amount, updated = final.updated
                FROM final_remainders final
                WHERE remainder.poolid = final.poolid
                  AND remainder.address = final.address
                RETURNING remainder.poolid
            )
            SELECT (SELECT count(*) FROM inserted_credits) AS creditcount,
                (SELECT count(*) FROM updated_remainders) AS remaindercount,
                (SELECT count(*) FROM updated_balances) AS balancecount";
        var applied = await con.QuerySingleAsync<PpsApplyCounts>(
            new CommandDefinition(apply, new
        {
            PoolIds = credits.Select(x => x.PoolId).ToArray(),
            AccountingIds = credits.Select(x => x.AccountingId).ToArray(),
            Addresses = credits.Select(x => x.Address).ToArray(),
            ArithmeticVersions = credits.Select(x => x.ArithmeticVersion).ToArray(),
            CalculatedAmounts = credits.Select(x => x.CalculatedAmount).ToArray(),
            Difficulties = credits.Select(x => x.Difficulty).ToArray(),
            NetworkDifficulties = credits.Select(x => x.NetworkDifficulty).ToArray(),
            RewardBases = credits.Select(x => x.RewardBasisSatoshis).ToArray(),
            CreatedValues = credits.Select(x => x.Created).ToArray(),
        }, tx, cancellationToken: ct));
        if(applied.CreditCount != credits.Length ||
           applied.RemainderCount != recipientCount ||
           applied.BalanceCount > recipientCount)
            throw new InvalidDataException(
                "PPS credit application did not update the complete batch");
    }

    private static async Task VerifyCommittedAccountingBatchesAsync(IDbConnection con,
        IDbTransaction tx, IReadOnlyList<ShareAccountingBatch> batches, CancellationToken ct)
    {
        if(batches.Count == 0)
            return;

        // Sender/receiver races can make an entire recorder batch a replay. Fetch
        // its evidence together rather than performing five round trips per share.
        // Keep all identity, count and payload checks, including retained projections.
        const string query = @"SELECT accountingid, projectioncount, payloadhash
            FROM share_accounting_groups WHERE accountingid = ANY(@ids);
            SELECT * FROM shares WHERE accountingid = ANY(@ids);
            SELECT * FROM pps_share_credits WHERE accountingid = ANY(@ids)";
        using var evidence = await con.QueryMultipleAsync(new CommandDefinition(query,
            new { ids = batches.Select(x => x.AccountingId).ToArray() }, tx,
            cancellationToken: ct));
        var groups = (await evidence.ReadAsync<AccountingGroupRow>()).ToDictionary(x => x.AccountingId);
        var shares = (await evidence.ReadAsync<Entities.Share>()).ToLookup(x => x.AccountingId);
        var credits = (await evidence.ReadAsync<PpsCreditRow>()).ToLookup(x => x.AccountingId);

        foreach(var batch in batches)
            VerifyCommittedAccountingBatch(batch, groups.GetValueOrDefault(batch.AccountingId),
                shares[batch.AccountingId].ToArray(), credits[batch.AccountingId].ToArray());
    }

    private static void VerifyCommittedAccountingBatch(ShareAccountingBatch batch,
        AccountingGroupRow group, Entities.Share[] committedShares, PpsCreditRow[] committedCredits)
    {

        if(group == null || group.ProjectionCount != batch.Shares.Length ||
           !Mining.ShareAccounting.MatchesPayloadHash(batch,group.PayloadHash))
        {
            if(group == null && batch.Created < batch.NewReceiptNotBefore)
                throw new InvalidDataException(
                    $"Share accounting id {batch.AccountingId:N} is older than the transactional replay horizon and has no retained receipt; preserve it for manual financial reconciliation");

            throw new InvalidDataException(
                $"Share accounting id {batch.AccountingId:N} conflicts with committed evidence");
        }

        // Each pool prunes settled share rows on its own payout boundary. A paired group may
        // therefore retain any subset of its original projections. The group and all original
        // rows were inserted in one transaction, so the durable payload hash is proof that a
        // smaller current set is retention, not a partial initial commit. PPS credits are durable
        // replay evidence and must remain complete.
        if(committedShares.Length > batch.Shares.Length ||
           committedCredits.Length != batch.PpsCredits.Length)
            throw new InvalidDataException(
                $"Share accounting id {batch.AccountingId:N} is incomplete; preserve recovery evidence and stop");

        if(committedShares.Length > 0)
        {
            foreach(var actual in committedShares)
            {
                var expected = batch.Shares.SingleOrDefault(x =>
                    string.Equals(x.PoolId, actual.PoolId, StringComparison.Ordinal));
                if(expected == null || actual.AccountingId != expected.AccountingId ||
                   actual.BlockHeight < 0 ||
                   (ulong) actual.BlockHeight != expected.BlockHeight ||
                   !string.Equals(actual.Miner, expected.Miner, StringComparison.Ordinal) ||
                   !string.Equals(actual.Worker, expected.Worker, StringComparison.Ordinal) ||
                   !string.Equals(actual.UserAgent, expected.UserAgent, StringComparison.Ordinal) ||
                   !string.Equals(actual.IpAddress, expected.IpAddress, StringComparison.Ordinal) ||
                   !string.Equals(actual.Source, expected.Source, StringComparison.Ordinal) ||
                   !string.Equals(actual.SessionId, expected.SessionId, StringComparison.Ordinal) ||
                   actual.Difficulty != expected.Difficulty ||
                   actual.ShareDifficulty != expected.ShareDifficulty ||
                   actual.ActualDifficulty != expected.ActualDifficulty ||
                   actual.NetworkDifficulty != expected.NetworkDifficulty ||
                   actual.AccountingRole != expected.AccountingRole ||
                   actual.RewardBasisSatoshis != expected.RewardBasisSatoshis ||
                   TruncateToPostgresTimestamp(actual.Created) !=
                   TruncateToPostgresTimestamp(expected.Created))
                    throw new InvalidDataException(
                        $"Share accounting id {batch.AccountingId:N} conflicts with committed projection evidence");
            }
        }

        foreach(var expected in batch.PpsCredits)
        {
            var actual = committedCredits.SingleOrDefault(x =>
                string.Equals(x.PoolId, expected.PoolId, StringComparison.Ordinal));
            if(actual == null || actual.AccountingId != expected.AccountingId ||
               !string.Equals(actual.Address, expected.Address, StringComparison.Ordinal) ||
               actual.CalculatedAmount != expected.CalculatedAmount ||
               actual.ArithmeticVersion != expected.ArithmeticVersion ||
               actual.Difficulty != expected.Difficulty ||
               actual.NetworkDifficulty != expected.NetworkDifficulty ||
               actual.RewardBasisSatoshis != expected.RewardBasisSatoshis ||
               TruncateToPostgresTimestamp(actual.Created) !=
               TruncateToPostgresTimestamp(expected.Created))
                throw new InvalidDataException(
                    $"PPS accounting id {batch.AccountingId:N} conflicts with committed credit evidence");
        }
    }

    private static DateTime TruncateToPostgresTimestamp(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, value.Kind);

    public async Task<Share[]> ReadSharesBeforeAsync(IDbConnection con, string poolId, DateTime before,
        bool inclusive, int pageSize, CancellationToken ct, IDbTransaction tx = null)
    {
        var query = @$"SELECT * FROM shares WHERE poolid = @poolId AND created {(inclusive ? " <= " : " < ")} @before
            ORDER BY created DESC FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.Share>(new CommandDefinition(query, new { poolId, before, pageSize }, tx, cancellationToken: ct)))
            .Select(mapper.Map<Share>)
            .ToArray();
    }

    // Equal timestamps must yield the same per-miner allocation after a restore or
    // table rewrite. Rows tied on these fields have identical economic weight.
    private const string RewardOrder = "created DESC, miner COLLATE \"C\", difficulty, networkdifficulty";

    private sealed class RewardRow : Entities.Share
    {
        public long? Relation { get; set; }
        public string Tuple { get; set; }
    }

    public async Task OpenPropRewardCursorAsync(IDbConnection con, IDbTransaction tx, Guid cursor,
        string poolId, DateTime through, CancellationToken ct, long? maxHeight = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        // Consume and score exactly the same rows at READ COMMITTED. Anything arriving
        // later stays in shares; rollback restores the entire round, including its credits.
        await con.ExecuteAsync(new CommandDefinition($@"DECLARE reward_{cursor:N} NO SCROLL CURSOR FOR
            SELECT s.*,tableoid::bigint AS relation,ctid::text AS tuple FROM shares s
            WHERE poolid=@poolId AND created<=@through {HeightFilter(maxHeight)} ORDER BY {RewardOrder} FOR UPDATE",
            new {poolId,through,maxHeight},tx,cancellationToken:ct));
    }

    public async Task<Share[]> ReadRewardPageAsync(IDbConnection con, IDbTransaction tx, Guid cursor,
        string poolId, DateTime through, bool first, int pageSize, CancellationToken ct, long? maxHeight = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if(pageSize is <= 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(pageSize));
        var name = $"reward_{cursor:N}";
        // A non-holdable cursor retains the query snapshot and position until
        // transaction end.
        if(first)
            await con.ExecuteAsync(new CommandDefinition($@"DECLARE {name} NO SCROLL CURSOR FOR
                SELECT * FROM shares WHERE poolid=@poolId AND created<=@through {HeightFilter(maxHeight)}
                ORDER BY {RewardOrder}", new {poolId,through,maxHeight},tx,cancellationToken:ct));
        var page = (await con.QueryAsync<RewardRow>(new CommandDefinition(
            $"FETCH FORWARD {pageSize} FROM {name}", transaction:tx,cancellationToken:ct))).AsList();
        if(page.Count > 0 && page[0].Relation.HasValue)
        {
            // Locators identify only these locked tuples within this transaction; they
            // never determine payout order and are not persisted across rewrites.
            foreach(var group in page.GroupBy(row => row.Relation.Value))
            {
                var tuples = group.Select(row => row.Tuple).ToArray();
                var deleted = await con.ExecuteAsync(new CommandDefinition(DeleteRewardPageSql,
                    new { poolId, relation = group.Key, tuples }, tx, cancellationToken:ct));
                if(deleted != tuples.Length)
                    throw new InvalidOperationException("PROP allocation did not consume its exact reward page");
            }
        }
        return page.Select(mapper.Map<Share>).ToArray();
    }

    // Build one runtime TID array per physical relation. The scalar array predicate
    // permits direct tuple lookup without a hash join against the full share history.
    internal const string DeleteRewardPageSql = @"DELETE FROM shares s
        WHERE s.poolid=@poolId AND s.tableoid=@relation::oid
          AND s.ctid = ANY(ARRAY(SELECT unnest(@tuples::text[])::tid))";

    private static string HeightFilter(long? maxHeight) => maxHeight.HasValue ? "AND blockheight<=@maxHeight" : "";

    public Task<long> CountSharesBeforeAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct, long? maxHeight = null)
    {
        var query = "SELECT count(*) FROM shares WHERE poolid = @poolId AND created < @before " + HeightFilter(maxHeight);

        return con.QuerySingleAsync<long>(new CommandDefinition(query, new { poolId, before, maxHeight }, tx, cancellationToken: ct));
    }

    public Task<long> CountSharesBeforeInclusiveAsync(IDbConnection con, IDbTransaction tx,
        string poolId, DateTime before, CancellationToken ct)
    {
        const string query =
            "SELECT count(*) FROM shares WHERE poolid = @poolId AND created <= @before";

        return con.QuerySingleAsync<long>(new CommandDefinition(query,
            new { poolId, before }, tx, cancellationToken: ct));
    }

    public Task<long> CountSharesByMinerAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, CancellationToken ct)
    {
        const string query = "SELECT count(*) FROM shares WHERE poolid = @poolId AND miner = @miner";

        return con.QuerySingleAsync<long>(new CommandDefinition(query, new { poolId, miner}, tx, cancellationToken: ct));
    }

    public Task<double?> GetEffortBetweenCreatedAsync(IDbConnection con, string poolId, double shareConst, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = "SELECT SUM((difficulty * @shareConst) / networkdifficulty) FROM shares WHERE poolid = @poolId AND created > @start AND created < @end";

        return con.QuerySingleAsync<double?>(new CommandDefinition(query, new { poolId, shareConst, start, end }, cancellationToken: ct));
    }

    public Task<double?> GetMinerEffortBetweenCreatedAsync(IDbConnection con, string poolId, string miner, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = "SELECT SUM(difficulty / networkdifficulty) FROM shares WHERE poolid = @poolId AND miner = @miner AND created > @start AND created < @end";

        return con.QuerySingleAsync<double?>(new CommandDefinition(query, new { poolId, miner, start, end }, cancellationToken: ct));
    }

    public Task DeleteSettledSoloSharesAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner,
        long height, DateTime through, CancellationToken ct) => con.ExecuteAsync(new CommandDefinition($@"
            WITH protected AS MATERIALIZED (
                SELECT b.blockheight,b.created,prev.created AS preceding,prev.blockheight AS previousheight
                FROM blocks b LEFT JOIN LATERAL (
                    SELECT created,blockheight FROM blocks WHERE poolid=b.poolid AND created<b.created
                        AND blockheight<=b.blockheight AND status IN ('pending','confirmed','orphaned','quarantined')
                        AND {BlockRepository.PublicBlockTypesFilter}
                    ORDER BY created DESC,blockheight DESC LIMIT 1
                ) prev ON true
                WHERE b.poolid=@poolId AND (b.created<=@through OR b.blockheight<=@height)
                    AND b.status IN ('pending','quarantined'))
            DELETE FROM shares s WHERE s.poolid=@poolId AND s.miner=@miner AND s.created<=@through AND s.blockheight<=@height
              AND NOT EXISTS (SELECT FROM protected b WHERE b.blockheight=s.blockheight OR
                  (b.created>=s.created AND (b.preceding IS NULL OR s.created>b.preceding OR s.blockheight>b.previousheight)))",
            new {poolId,miner,through,height},tx,cancellationToken:ct));

    public Task<int> DeleteSettledBeamSoloSharesAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner,
        long height, DateTime through, CancellationToken ct) => con.ExecuteAsync(new CommandDefinition($@"
            WITH protected AS MATERIALIZED (
                SELECT b.blockheight, b.created, (SELECT max(created) FROM blocks
                    WHERE poolid=b.poolid AND created < b.created
                      AND status IN ('pending','confirmed','orphaned','quarantined')
                      AND {BlockRepository.PublicBlockTypesFilter}) AS preceding
                FROM blocks b WHERE b.poolid=@poolId AND b.miner=@miner AND b.blockheight <> @height
                  AND (b.created<=@through OR b.blockheight<=@height)
                  AND b.status IN ('pending','quarantined'))
            DELETE FROM shares s WHERE s.poolid = @poolId AND s.miner = @miner
               AND s.blockheight <= @height AND s.created <= @through
               AND NOT EXISTS (
                    SELECT FROM protected b WHERE s.blockheight = b.blockheight OR
                       (s.created <= b.created AND (b.preceding IS NULL OR s.created > b.preceding)))",
            new { poolId, miner, height, through }, tx, cancellationToken: ct));

    public async Task DeleteSharesBeforeAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct, long? maxHeight = null)
    {
        var query = "DELETE FROM shares WHERE poolid = @poolId AND created < @before " + HeightFilter(maxHeight);

        await con.ExecuteAsync(new CommandDefinition(query, new { poolId, before, maxHeight }, tx, cancellationToken: ct));
    }

    public async Task DeleteSharesBeforeInclusiveAsync(IDbConnection con, IDbTransaction tx,
        string poolId, DateTime before, CancellationToken ct)
    {
        const string query =
            "DELETE FROM shares WHERE poolid = @poolId AND created <= @before";

        await con.ExecuteAsync(new CommandDefinition(query, new { poolId, before }, tx,
            cancellationToken: ct));
    }

    public async Task<ShareAccountingPruneResult> PruneSharesBeforeInclusiveAsync(
        IDbConnection con, IDbTransaction tx, string poolId, DateTime before,
        int batchSize, CancellationToken ct)
    {
        if(batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        var controlled=await Blockchain.MergedRouteContract.InstalledAsync(con,tx,ct);
        if(controlled ? !await con.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT miningcore_route_control.pps_retention_v2('shares'::regclass::oid,'blocks'::regclass::oid,@poolId)",
                new {poolId},tx,cancellationToken:ct)) :
            await con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@poolId
                AND status IN ('pending','quarantined') AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
                AND type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim'))",new {poolId},tx,cancellationToken:ct)))
            return new ShareAccountingPruneResult(0,false);

        const string query = @"WITH candidates AS (
                SELECT tableoid, ctid FROM shares
                WHERE poolid = @poolId AND created <= @before
                ORDER BY created, tableoid, ctid LIMIT @batchSize), deleted AS (
                DELETE FROM shares value USING candidates
                WHERE value.poolid = @poolId AND value.created <= @before
                  AND value.tableoid = candidates.tableoid
                  AND value.ctid = candidates.ctid RETURNING 1)
            SELECT count(*)::int FROM deleted;
            SELECT EXISTS(SELECT 1 FROM shares
                WHERE poolid = @poolId AND created <= @before)";
        using var grid = await con.QueryMultipleAsync(new CommandDefinition(query,
            new { poolId, before, batchSize }, tx, cancellationToken: ct));
        return new ShareAccountingPruneResult(
            await grid.ReadSingleAsync<int>(), await grid.ReadSingleAsync<bool>());
    }

    public async Task<ShareAccountingPruneResult> PruneShareAccountingEvidenceBeforeAsync(
        IDbConnection con, IDbTransaction tx, DateTime before, int batchSize,
        CancellationToken ct)
    {
        // The replay-age check rejects old relay and recovery records before persistence. Once
        // that horizon passes, detailed liabilities and compact group receipts may be pruned
        // without allowing a duplicate credit. Operators that require longer audit retention
        // archive these rows first using the documented database procedure. Keep remainder rows:
        // they are one per recipient and preserve exact sub-unit carry across retention windows.
        if(batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        const string cursorQuery = @"SELECT cursorcreated, cursoraccountingid
            FROM share_accounting_prune_state
            WHERE singletonid = 1
            FOR UPDATE";
        var cursor = await con.QuerySingleOrDefaultAsync<AccountingGroupPruneCursor>(
            new CommandDefinition(cursorQuery, transaction: tx,
                cancellationToken: ct));
        if(cursor == null || cursor.CursorCreated.HasValue !=
            cursor.CursorAccountingId.HasValue)
            throw new InvalidDataException(
                "Share-accounting retention cursor is missing or invalid; reapply add_share_accounting.sql");

        var afterCursorPredicate = cursor.CursorCreated.HasValue
            ? @"AND (accounting.created, accounting.accountingid) >
                    (@cursorCreated, @cursorAccountingId)"
            : string.Empty;
        var query = @"WITH candidates AS (
                SELECT id FROM balance_changes
                WHERE usage = 'PPS share credit' AND created <= @before
                ORDER BY created, id LIMIT @batchSize), deleted AS (
                DELETE FROM balance_changes changes USING candidates
                WHERE changes.id = candidates.id
                RETURNING 1)
            SELECT count(*)::int FROM deleted;
            WITH candidates AS (
                SELECT poolid, accountingid FROM pps_share_credits
                WHERE created <= @before
                ORDER BY created, poolid, accountingid LIMIT @batchSize),
            deleted AS (
                DELETE FROM pps_share_credits credits USING candidates
                WHERE credits.poolid = candidates.poolid
                  AND credits.accountingid = candidates.accountingid
                RETURNING 1)
            SELECT count(*)::int FROM deleted;
            WITH after_cursor AS MATERIALIZED (
                SELECT accounting.accountingid, accounting.created
                FROM share_accounting_groups accounting
                WHERE accounting.created <= @before
                  " + afterCursorPredicate + @"
                ORDER BY accounting.created, accounting.accountingid
                LIMIT @candidateScanSize), scan_window AS MATERIALIZED (
                SELECT accountingid, created FROM after_cursor
                UNION ALL
                (SELECT accounting.accountingid, accounting.created
                 FROM share_accounting_groups accounting
                 WHERE accounting.created <= @before
                   AND NOT EXISTS(SELECT 1 FROM after_cursor)
                 ORDER BY accounting.created, accounting.accountingid
                 LIMIT @candidateScanSize)), numbered AS MATERIALIZED (
                SELECT accountingid, created,
                    row_number() OVER (ORDER BY created, accountingid) AS position
                FROM scan_window), examined AS MATERIALIZED (
                SELECT accountingid, created, position
                FROM numbered WHERE position <= @batchSize), candidates AS (
                SELECT examined.accountingid
                FROM examined
                WHERE NOT EXISTS (SELECT 1 FROM shares
                      WHERE shares.accountingid = examined.accountingid)
                  AND NOT EXISTS (SELECT 1 FROM pps_share_credits credits
                      WHERE credits.accountingid = examined.accountingid)),
            cursor_update AS (
                UPDATE share_accounting_prune_state state SET
                    cursorcreated = CASE WHEN EXISTS(
                        SELECT 1 FROM numbered WHERE position > @batchSize)
                        THEN (SELECT created FROM examined
                            ORDER BY position DESC LIMIT 1)
                        ELSE NULL END,
                    cursoraccountingid = CASE WHEN EXISTS(
                        SELECT 1 FROM numbered WHERE position > @batchSize)
                        THEN (SELECT accountingid FROM examined
                            ORDER BY position DESC LIMIT 1)
                        ELSE NULL END
                WHERE state.singletonid = 1
                RETURNING 1),
            deleted AS (
                DELETE FROM share_accounting_groups accounting USING candidates
                WHERE accounting.accountingid = candidates.accountingid
                RETURNING accounting.accountingid)
            SELECT (SELECT count(*)::int FROM deleted) AS PrunedRows,
                EXISTS(SELECT 1 FROM numbered
                    WHERE position > @batchSize) AS HasMore,
                (SELECT count(*)::int FROM cursor_update) AS CursorRows;
            SELECT EXISTS(SELECT 1 FROM balance_changes
                    WHERE usage = 'PPS share credit' AND created <= @before)
                OR EXISTS(SELECT 1 FROM pps_share_credits
                    WHERE created <= @before)";
        using var grid = await con.QueryMultipleAsync(new CommandDefinition(
            query, new
            {
                before,
                batchSize,
                candidateScanSize = (long) batchSize + 1,
                cursorCreated = cursor.CursorCreated,
                cursorAccountingId = cursor.CursorAccountingId,
            }, tx, cancellationToken: ct));
        var pruned = await grid.ReadSingleAsync<int>() +
            await grid.ReadSingleAsync<int>();
        var groupResult = await grid.ReadSingleAsync<AccountingGroupPruneRow>();
        if(groupResult.CursorRows != 1)
            throw new InvalidDataException(
                "Share-accounting retention cursor is missing or invalid; reapply add_share_accounting.sql");
        pruned += groupResult.PrunedRows;
        var tableHasMore = await grid.ReadSingleAsync<bool>();
        var hasMore = groupResult.HasMore || tableHasMore;
        return new ShareAccountingPruneResult(pruned, hasMore);
    }

    private sealed class PpsApplyCounts
    {
        public int CreditCount { get; init; }
        public int RemainderCount { get; init; }
        public int BalanceCount { get; init; }
    }

    public async Task<Dictionary<string,double>> GetDiscardedDifficultyAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct, long? maxHeight = null) =>
        (await con.QueryAsync<(string Miner,double Difficulty)>(new CommandDefinition(
            $"SELECT miner,sum(difficulty) FROM shares WHERE poolid=@poolId AND created<@before {HeightFilter(maxHeight)} GROUP BY miner",
            new {poolId,before,maxHeight},tx,cancellationToken:ct))).ToDictionary(x=>x.Miner,x=>x.Difficulty);

    internal const string MergedEffortQuery = @"SELECT sum(weight),sum(weight) FILTER (WHERE miner=@miner) FROM
        (SELECT miner,difficulty/networkdifficulty AS weight FROM shares WHERE poolid=@poolId AND
            created>@start AND created<=@end AND blockheight<=@maxHeight
         UNION ALL SELECT miner,difficulty/networkdifficulty FROM shares WHERE poolid=@poolId AND
            blockheight>@previousHeight AND blockheight<=@maxHeight AND created<=@start AND created<=@end) eligible";

    public Task<(double? Pool,double? Finder)> GetRoundEffortAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, DateTime start, DateTime end, CancellationToken ct, long? maxHeight = null, long? previousHeight = null) =>
        con.QuerySingleAsync<(double?,double?)>(new CommandDefinition(previousHeight.HasValue && maxHeight.HasValue ? MergedEffortQuery :
            @"SELECT sum(difficulty/networkdifficulty), sum(difficulty/networkdifficulty) FILTER (WHERE miner=@miner)
              FROM shares WHERE poolid=@poolId AND created<=@end AND created>@start " + HeightFilter(maxHeight),
            new {poolId,miner,start,end,maxHeight,previousHeight},tx,cancellationToken:ct));

    public Task<double?> GetAccumulatedShareDifficultyBetweenAsync(IDbConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = "SELECT SUM(difficulty) FROM shares WHERE poolid = @poolId AND created > @start AND created < @end";

        return con.QuerySingleAsync<double?>(new CommandDefinition(query, new { poolId, start, end }, cancellationToken: ct));
    }

    public Task<double?> GetMinerShareDifficultyBetweenAsync(IDbConnection con, string poolId, string miner, DateTime start, DateTime end, CancellationToken ct, IDbTransaction tx = null)
    {
        const string query = "SELECT SUM(difficulty / networkdifficulty) FROM shares WHERE poolid = @poolId AND miner = @miner AND created > @start AND created <= @end";

        return con.QuerySingleAsync<double?>(new CommandDefinition(query, new { poolId, miner, start, end }, tx, cancellationToken: ct));
    }

    public Task<double?> GetEffectiveAccumulatedShareDifficultyBetweenAsync(IDbConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct, IDbTransaction tx = null)
    {
        const string query = "SELECT SUM(difficulty / networkdifficulty) FROM shares WHERE poolid = @poolId AND created > @start AND created <= @end";

        return con.QuerySingleAsync<double?>(new CommandDefinition(query, new { poolId, start, end }, tx, cancellationToken: ct));
    }

    public async Task<MinerWorkerHashes[]> GetHashAccumulationBetweenAsync(IDbConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = @"SELECT SUM(difficulty), COUNT(difficulty), MIN(created) AS firstshare, MAX(created) AS lastshare, miner, worker FROM shares
            WHERE poolid = @poolId AND created >= @start AND created <= @end
            GROUP BY miner, worker";

        return (await con.QueryAsync<MinerWorkerHashes>(new CommandDefinition(query, new { poolId, start, end }, cancellationToken: ct)))
            .ToArray();
    }

    public async Task<KeyValuePair<string, double>[]> GetAccumulatedUserAgentShareDifficultyBetweenAsync(
        IDbConnection con, string poolId, DateTime start, DateTime end, bool byVersion, CancellationToken ct)
    {
        const string query = @"SELECT SUM(difficulty) AS value, REGEXP_REPLACE(useragent, '/.+', '') AS key FROM shares
                WHERE poolid = @poolId AND created > @start AND created < @end
                GROUP BY key ORDER BY value DESC";

        const string queryByVersion = @"SELECT SUM(difficulty) AS value, useragent AS key FROM shares
            WHERE poolid = @poolId AND created > @start AND created < @end
            GROUP BY key ORDER BY value DESC";

        return (await con.QueryAsync<KeyValuePair<string, double>>(new CommandDefinition(!byVersion ? query : queryByVersion, new { poolId, start, end }, cancellationToken: ct)))
            .ToArray();
    }

    public async Task<string[]> GetRecentyUsedIpAddressesAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, CancellationToken ct)
    {
        const string query = @"SELECT DISTINCT s.ipaddress FROM (SELECT * FROM shares
            WHERE poolid = @poolId AND miner = @miner AND ipaddress <> '' ORDER BY created DESC LIMIT 100) s";

        return (await con.QueryAsync<string>(new CommandDefinition(query, new { poolId, miner }, tx, cancellationToken: ct)))
            .ToArray();
    }
}
