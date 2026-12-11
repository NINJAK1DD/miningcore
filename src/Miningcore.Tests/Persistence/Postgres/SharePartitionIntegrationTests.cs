using System;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Dapper;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Persistence.Postgres;
using Npgsql;
using Miningcore.Tests.Util.Postgres;
using Xunit;

namespace Miningcore.Tests.Persistence.Postgres;

public class SharePartitionIntegrationTests
{
    [PostgresIntegrationFact]
    public async Task PartitionAppendix_RebuildsParentTransactionally()
    {
        var connectionString = Environment.GetEnvironmentVariable(
            "MININGCORE_TEST_POSTGRES");
        var schema = $"miningcore_share_appendix_{Guid.NewGuid():N}";
        var owner = $"beam_fixture_{Guid.NewGuid():N}";
        var createdOwner = false;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        try
        {
            await connection.ExecuteAsync($@"
                CREATE SCHEMA {schema};
                SET search_path TO {schema}, public;
                CREATE TABLE shares(poolid text NOT NULL);
            ");

            var scriptPath = PostgresTestScripts.PathFor("createdb_postgresql_11_appendix.sql");
            var script = await System.IO.File.ReadAllTextAsync(scriptPath);

            // Dapper executes SQL rather than psql meta-commands. Removing this one directive
            // lets CI exercise the exact transaction, role switch, table and index definitions.
            script = script.Replace("\\set ON_ERROR_STOP on", string.Empty,
                StringComparison.Ordinal);
            await connection.ExecuteAsync(script);

            Assert.Equal("p", await connection.ExecuteScalarAsync<string>(
                "SELECT relkind::text FROM pg_class WHERE oid = to_regclass('shares')"));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(@"
                SELECT count(*)
                FROM pg_inherits
                WHERE inhparent = to_regclass('shares')"));
            Assert.Equal(11, await connection.ExecuteScalarAsync<int>(@"
                SELECT count(*)
                FROM pg_indexes
                WHERE schemaname = current_schema()
                  AND tablename = 'shares'"));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(@"
                SELECT count(*) FROM pg_constraint
                WHERE conrelid = to_regclass('shares')
                  AND conname = 'fk_shares_accounting_group'"));

            await connection.ExecuteAsync(@"
                CREATE TABLE balance_changes(
                    id bigserial PRIMARY KEY, poolid text NOT NULL,
                    address text NOT NULL, amount decimal(28,12) NOT NULL,
                    usage text NULL, tags text[] NULL,
                    created timestamptz NOT NULL);
            ");
            var migrationPath = PostgresTestScripts.PathFor("add_share_accounting.sql");
            var migration = (await System.IO.File.ReadAllTextAsync(migrationPath))
                .Replace("\\set ON_ERROR_STOP on", string.Empty,
                    StringComparison.Ordinal);
            await connection.ExecuteAsync(migration);
            // Exercise the standalone Beam migration as a non-superuser before the
            // destructive, explicitly opted-in partition conversion.
            if(await connection.ExecuteScalarAsync<bool>("SELECT rolsuper FROM pg_roles WHERE rolname=current_user"))
            {
                await connection.ExecuteAsync($"CREATE ROLE {owner} NOLOGIN NOSUPERUSER");
                createdOwner=true;
                await connection.ExecuteAsync($"GRANT USAGE,CREATE ON SCHEMA {schema} TO {owner}; ALTER TABLE shares OWNER TO {owner}; SET ROLE {owner}");
            }
            var beamMigration=(await System.IO.File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_beam_receipts.sql")))
                .Replace("\\set ON_ERROR_STOP on",string.Empty,StringComparison.Ordinal);
            await connection.ExecuteAsync("CREATE INDEX idx_shares_beam_legacy_finder ON shares(poolid,blockheight,miner) WHERE beamproof IS NULL");
            await connection.ExecuteAsync(@"CREATE TABLE blocks(poolid text,blockheight bigint,miner text,created timestamptz,
                    source text,networkdifficulty double precision,status text,transactionconfirmationdata text,id bigserial PRIMARY KEY,hash text);
                CREATE TABLE shares_old PARTITION OF shares FOR VALUES IN ('old-beam');
                INSERT INTO shares(poolid,blockheight,miner,ipaddress,difficulty,networkdifficulty,created)
                    VALUES('old-beam',10,'finder','',1,2,now());
                INSERT INTO blocks(poolid,blockheight,miner,created,source,networkdifficulty,status,transactionconfirmationdata,hash)
                    SELECT poolid,blockheight,miner,created,source,networkdifficulty,'confirmed','beam-released-v1:old',repeat('a',64)
                    FROM shares WHERE poolid='old-beam'");
            var stopped=await Assert.ThrowsAsync<PostgresException>(()=>connection.ExecuteAsync(beamMigration));
            Assert.Equal("55000",stopped.SqlState);
            await connection.ExecuteAsync("ROLLBACK");
            Assert.True(await connection.ExecuteScalarAsync<bool>("SELECT to_regclass('beam_receipt_gate') IS NULL"));
            // Simulate reconciliation from independent evidence, not an automatic backfill.
            await connection.ExecuteAsync("UPDATE shares SET beamproof='verified-fixture' WHERE poolid='old-beam'");
            await connection.ExecuteAsync(@"CREATE TABLE beam_proof_claims(poolid text,proofkey text,claimkey text,
                outcomes smallint NOT NULL DEFAULT 0 CHECK(outcomes BETWEEN 0 AND 3), PRIMARY KEY(poolid,proofkey,claimkey),
                resolution smallint CHECK(resolution IN (1,2) AND outcomes=3),resolutionaudit jsonb)");
            await connection.ExecuteAsync(beamMigration);
            await connection.ExecuteAsync(beamMigration);
            await connection.ExecuteAsync("INSERT INTO beam_proof_claims(poolid,proofkey,claimkey) VALUES('probe','proof','claim')");
            Assert.False(await connection.ExecuteScalarAsync<bool>("SELECT has_table_privilege(current_user,'miningcore_beam_control.decisions','UPDATE,INSERT,DELETE,TRUNCATE')"));
            Assert.True(await connection.ExecuteScalarAsync<bool>("SELECT to_regclass('idx_shares_beam_legacy_finder') IS NULL"));
            await connection.ExecuteAsync("DROP TABLE shares_old");
            await connection.ExecuteAsync("RESET ROLE");
            await connection.ExecuteAsync(script);
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(@"
                SELECT count(*) FROM pg_constraint
                WHERE conrelid = to_regclass('shares')
                  AND conname = 'fk_shares_accounting_group'
                  AND contype = 'f' AND convalidated"));
            var repository = new ShareRepository(AutoMapperFactory.CreateMapper());
            Assert.True(await repository.HasShareAccountingSchemaAsync(connection,
                CancellationToken.None));
            await connection.ExecuteAsync("CREATE TABLE shares_beam PARTITION OF shares FOR VALUES IN ('beam')");
            Assert.True(await connection.ExecuteScalarAsync<bool>(@"SELECT EXISTS (
                SELECT FROM pg_inherits h JOIN pg_index i ON i.indexrelid=h.inhrelid
                WHERE h.inhparent='idx_shares_pool_height_created'::regclass
                AND i.indrelid='shares_beam'::regclass AND i.indisvalid AND i.indisready)"));
            Assert.Equal("proof-key", await connection.ExecuteScalarAsync<string>(@"INSERT INTO shares
                (poolid,blockheight,difficulty,networkdifficulty,miner,ipaddress,created,beamproof)
                VALUES ('beam',1,1,1,'finder','',now(),'proof-key') RETURNING beamproof"));
            Assert.True(await connection.ExecuteScalarAsync<bool>(@"SELECT indisvalid AND indisready FROM pg_index
                WHERE indexrelid='idx_shares_beamproof'::regclass"));
            Assert.True(await connection.ExecuteScalarAsync<bool>("SELECT to_regclass('idx_shares_beam_legacy_finder') IS NULL"));
            var mixed=new ClusterConfig {Persistence=new PersistenceConfig {Postgres=new PostgresConfig()},
                ShareRelay=new ShareRelayConfig {PersistBeamCandidates=true},
                Pools=[new PoolConfig {Id="beam",Enabled=true,Template=new BeamCoinTemplate()},
                    new PoolConfig {Id="remote-only",Enabled=true,Template=new BitcoinTemplate()}]};
            var factory=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(connectionString) {SearchPath=schema+",public"}.ConnectionString);
            await connection.ExecuteAsync("CREATE TABLE shares_maintenance PARTITION OF shares FOR VALUES IN ('maintenance')");
            await connection.ExecuteAsync("CREATE TABLE payout_manager_ownership(id int); CREATE TABLE share_recovery_imports(filehash text)");
            var snapshot=await WalletLedger.CaptureAsync(connection,null,default);
            Assert.NotNull(snapshot.Intake);
            var stamp=new RecoveryJournalOrigins();
            stamp.Add(RecoveryJournalOrigins.Stamp(snapshot.JournalOrigin,'i',snapshot.Intake));
            await using(var maintenance=await connection.BeginTransactionAsync())
            {
                await connection.ExecuteAsync("LOCK TABLE ONLY shares_maintenance IN ACCESS EXCLUSIVE MODE",transaction:maintenance);
                await factory.RunTx(async(c,t)=>{
                    await c.ExecuteAsync("SET LOCAL lock_timeout='2s'",transaction:t);
                    await WalletLedger.PinAsync(c,t,snapshot,WalletLedger.Scope.Intake,default);
                    await BlockRepository.RequireBeamStorageAsync(c,t);
                    await c.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,difficulty,networkdifficulty,miner,ipaddress,created)
                        VALUES ('beam',2,1,1,'active','',now())",transaction:t);
                });
                await maintenance.RollbackAsync();
            }
            await Program.EnsureSharePartitionsAsync(false,mixed,factory,repository,default);
            await connection.ExecuteAsync("ALTER TABLE shares DETACH PARTITION shares_beam");
            var missing=await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureSharePartitionsAsync(false,mixed,factory,repository,default));
            Assert.Contains("\"beam\"",missing.Message);
            Assert.DoesNotContain("remote-only",missing.Message);
            await connection.ExecuteAsync("CREATE TABLE replacement_beam PARTITION OF shares FOR VALUES IN ('beam')");
            await Assert.ThrowsAsync<LedgerVerificationException>(()=>factory.RunTx((c,t)=>
                WalletLedger.PinAsync(c,t,snapshot,WalletLedger.Scope.Intake,default)));
            Assert.NotEqual(stamp.Binding,await RecoveryJournalOrigins.DestinationAsync(repository,connection,null,stamp.Binding));
        }
        finally
        {
            await connection.ExecuteAsync(
                "ROLLBACK; RESET ROLE; SET search_path TO public");
            await connection.ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            if(createdOwner)
            {
                if(await connection.ExecuteScalarAsync<bool>("SELECT to_regclass('miningcore_beam_control.decisions') IS NOT NULL"))
                    await connection.ExecuteAsync($"REVOKE ALL ON ALL TABLES IN SCHEMA miningcore_beam_control FROM {owner}; REVOKE ALL ON ALL FUNCTIONS IN SCHEMA miningcore_beam_control FROM {owner}; REVOKE ALL ON SCHEMA miningcore_beam_control FROM {owner}");
                await connection.ExecuteAsync($"DROP ROLE {owner}");
            }
        }
    }

    [PostgresIntegrationFact]
    public async Task PartitionedPrune_ConfinesCtidCandidatesToRequestedPool()
    {
        var connectionString = Environment.GetEnvironmentVariable(
            "MININGCORE_TEST_POSTGRES");
        var schema = $"miningcore_share_prune_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        try
        {
            await connection.ExecuteAsync($@"
                CREATE SCHEMA {schema};
                SET search_path TO {schema}, public;
                CREATE TABLE shares(
                    poolid text NOT NULL, created timestamptz NOT NULL)
                    PARTITION BY LIST(poolid);
                CREATE TABLE blocks(poolid text,status text,type text);
                CREATE TABLE shares_ltc PARTITION OF shares
                    FOR VALUES IN ('ltc') PARTITION BY RANGE(created);
                CREATE TABLE shares_old PARTITION OF shares_ltc FOR VALUES FROM (MINVALUE) TO ('2001-01-01');
                CREATE TABLE shares_current PARTITION OF shares_ltc DEFAULT;
                CREATE TABLE shares_doge PARTITION OF shares
                    FOR VALUES IN ('doge');
                INSERT INTO shares(poolid, created)
                    SELECT 'ltc', '2000-01-01'::timestamptz
                    FROM generate_series(1, 4);
                INSERT INTO shares VALUES ('ltc', now());
                INSERT INTO shares(poolid, created)
                    SELECT 'doge', now()
                    FROM generate_series(1, 4);
            ");
            var repository = new ShareRepository(AutoMapperFactory.CreateMapper());

            Assert.True(await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM shares_old o JOIN shares_current n ON n.ctid=o.ctid)"));
            await using(var transaction = await connection.BeginTransactionAsync())
            {
                var result = await repository.PruneSharesBeforeInclusiveAsync(
                    connection, transaction, "ltc", DateTime.UtcNow.AddDays(-7),
                    1, CancellationToken.None);
                Assert.Equal(1, result.PrunedRows);
                Assert.True(result.HasMore);
                await transaction.CommitAsync();
            }

            Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM shares_current"));
            Assert.Equal(3, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM shares_old"));
            Assert.Equal(4, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM shares WHERE poolid='doge'"));
        }
        finally
        {
            await connection.ExecuteAsync("ROLLBACK; SET search_path TO public");
            await connection.ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE");
        }
    }

    [PostgresIntegrationFact]
    public async Task Preflight_DetectsMissingListPartitionsAndAcceptsDefaultPartition()
    {
        var connectionString = Environment.GetEnvironmentVariable(
            "MININGCORE_TEST_POSTGRES");
        var schema = $"miningcore_share_partition_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        try
        {
            await connection.ExecuteAsync($@"
                CREATE SCHEMA {schema};
                SET search_path TO {schema}, public;
                CREATE TABLE shares(poolid text NOT NULL);
            ");

            var mapper = AutoMapperFactory.CreateMapper();
            var repository = new ShareRepository(mapper);
            var configuredPools = new[]
            {
                "btc1-solo",
                "ltc1-solo",
                "ltc1",
                "doge1-solo",
                "quote'pool",
            };

            // The normal, unpartitioned schema needs no per-pool child tables.
            Assert.Empty(await repository.GetMissingSharePartitionsAsync(connection,
                configuredPools, CancellationToken.None));

            await connection.ExecuteAsync(@"
                DROP TABLE shares;
                CREATE TABLE shares(poolid text NOT NULL) PARTITION BY LIST(poolid);
                CREATE TABLE shares_btc_ltc PARTITION OF shares
                    FOR VALUES IN ('btc1-solo', 'ltc1-solo', 'quote''pool');
            ");

            // Bounds are matched as quoted SQL literals, not unsafe parameters or substrings.
            Assert.Equal(new[] { "doge1-solo", "ltc1" },
                await repository.GetMissingSharePartitionsAsync(connection,
                    configuredPools, CancellationToken.None));

            // Matching the exact partition bound must also reflect actual PostgreSQL routing.
            await connection.ExecuteAsync(
                "INSERT INTO shares(poolid) VALUES" +
                "('btc1-solo'), ('ltc1-solo'), ('quote''pool')");
            Assert.Equal(3, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM shares"));

            await connection.ExecuteAsync(@"
                CREATE TABLE shares_other PARTITION OF shares DEFAULT;
                INSERT INTO shares(poolid) VALUES('doge1-solo'), ('ltc1');
            ");

            Assert.Empty(await repository.GetMissingSharePartitionsAsync(connection,
                configuredPools, CancellationToken.None));
            Assert.Equal(5, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM shares"));
        }
        finally
        {
            await connection.ExecuteAsync("SET search_path TO public");
            await connection.ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE");
        }
    }
}
