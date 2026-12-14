using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Miningcore.Payments;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;

namespace Miningcore.Tests.Util.Postgres;

internal sealed class WalletControlTestDatabase : IAsyncDisposable
{
    private readonly string name = "wallet_control_" + Guid.NewGuid().ToString("N");
    public string AppRole => name + "_app";
    internal string OwnerRole => name + "_owner";
    public string OperatorRole => name + "_op";
    public string ControlOwnerRole => name + "_control";
    private NpgsqlConnection root;
    public NpgsqlConnection Admin { get; private set; }
    public NpgsqlConnection Operator { get; private set; }
    public PgConnectionFactory Factory { get; private set; }
    public PgConnectionFactory AdminFactory { get; private set; }
    private string appConnectionString;
    internal string ConnectionString => appConnectionString;
    public Process StartProbe()
    {
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Miningcore.Tests.ProcessHost.dll"));
        start.ArgumentList.Add("wallet-control-probe");
        start.Environment["MININGCORE_TEST_POSTGRES"] = appConnectionString;
        return Process.Start(start);
    }
    public async Task ReconnectObservers()
    {
        foreach(var connection in new[] { root, Admin, Operator })
        {
            await connection.CloseAsync();
            await connection.OpenAsync();
        }
    }
    public static async Task<WalletControlTestDatabase> Create(string connectionString = null, bool installControl = true)
    {
        var db = new WalletControlTestDatabase();
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connectionString ?? Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES"))
            { Pooling = false, SearchPath = "public", CommandTimeout = 15 };
            db.root = new NpgsqlConnection(settings.ConnectionString);
            await db.root.OpenAsync();
            var password = Guid.NewGuid().ToString("N");
            await db.root.ExecuteAsync($"CREATE ROLE {db.AppRole} LOGIN PASSWORD '{password}'; CREATE ROLE {db.OperatorRole} LOGIN PASSWORD '{password}'; CREATE ROLE {db.OwnerRole}");
            await db.root.ExecuteAsync($"CREATE DATABASE {db.name} OWNER {db.OwnerRole}");
            settings.Database = db.name;
            db.AdminFactory = new PgConnectionFactory(settings.ConnectionString);
            db.Admin = new NpgsqlConnection(settings.ConnectionString);
            await db.Admin.OpenAsync();
            var schema = await File.ReadAllTextAsync(PostgresTestScripts.PathFor("createdb.sql"));
            await db.Admin.ExecuteAsync(schema.Replace("SET ROLE miningcore;", $"SET ROLE {db.OwnerRole};"));
            await db.Admin.ExecuteAsync("RESET ROLE");
            await db.Admin.ExecuteAsync($"GRANT USAGE ON SCHEMA public TO {db.AppRole}; GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA public TO {db.AppRole}; GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO {db.AppRole}");
            // Match createdb.sql's administrative PPS boundary for the distinct
            // runtime login too. The general accounting grants must not make
            // arithmetic cutover evidence writable by a service process.
            await db.Admin.ExecuteAsync($"REVOKE ALL ON pps_arithmetic_transitions FROM {db.AppRole}; GRANT SELECT ON pps_arithmetic_transitions TO {db.AppRole}");
            await db.Admin.ExecuteAsync($"GRANT USAGE ON SCHEMA miningcore_beam_control TO {db.AppRole}; GRANT SELECT ON miningcore_beam_control.decisions TO {db.AppRole}; GRANT INSERT,SELECT ON miningcore_beam_control.holds TO {db.AppRole}; GRANT EXECUTE ON FUNCTION {BlockRepository.BeamValidator} TO {db.AppRole}");
            if(installControl) await db.InstallControl();
            settings.Username = db.AppRole; settings.Password = password;
            db.appConnectionString = settings.ConnectionString;
            db.Factory = new PgConnectionFactory(settings.ConnectionString);
            settings.Username = db.OperatorRole;
            db.Operator = new NpgsqlConnection(settings.ConnectionString);
            await db.Operator.OpenAsync();
            return db;
        }
        catch { await db.DisposeAsync(); throw; }
    }
    public Task<WalletPayoutControlState> State() => WalletPayoutControlState.ReadAsync(Factory, CancellationToken.None);
    public async Task<NpgsqlConnection> CreateControlOwner()
    {
        var password = Guid.NewGuid().ToString("N");
        await Admin.ExecuteAsync($"CREATE ROLE {ControlOwnerRole} LOGIN PASSWORD '{password}'; GRANT CREATE ON DATABASE {name} TO {ControlOwnerRole}");
        var settings = new NpgsqlConnectionStringBuilder(appConnectionString)
            { Username = ControlOwnerRole, Password = password };
        var owner = new NpgsqlConnection(settings.ConnectionString);
        try { await owner.OpenAsync(); return owner; }
        catch { await owner.DisposeAsync(); throw; }
    }
    public async Task InstallControl()
    {
        await Admin.ExecuteAsync("SELECT set_config('miningcore.wallet_control_app_role',@role,false)", new { role = AppRole });
        await Admin.ExecuteAsync(await File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_wallet_payout_control.sql")));
        await Admin.ExecuteAsync($"""
            GRANT USAGE ON SCHEMA miningcore_payout_control TO {OperatorRole};
            GRANT SELECT ON ALL TABLES IN SCHEMA miningcore_payout_control TO {OperatorRole};
            GRANT EXECUTE ON FUNCTION miningcore_payout_control.set_paused(boolean,bigint,text),
                miningcore_payout_control.reconcile_batch(uuid,bigint,text) TO {OperatorRole};
            """);
    }
    public async Task SetPaused(bool paused) => await Operator.ExecuteAsync(
        "SELECT miningcore_payout_control.set_paused(@paused,@revision,'integration incident')",
        new { paused, revision = (await State()).Revision });
    public Task KillGuard() => Admin.ExecuteAsync("""
        SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype='advisory'
        AND database=(SELECT oid FROM pg_database WHERE datname=current_database())
        AND classid=19779 AND objid=5259609 AND granted
        """);
    public Task RevokeAdmission() => Admin.ExecuteAsync($"REVOKE EXECUTE ON FUNCTION miningcore_payout_control.begin_batch(uuid,uuid,bigint,text,text) FROM {AppRole}");
    public async ValueTask DisposeAsync()
    {
        if(Operator != null) await Operator.DisposeAsync();
        if(Admin != null) await Admin.DisposeAsync();
        if(root != null)
        {
            await root.ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            await root.ExecuteAsync($"DROP ROLE IF EXISTS {AppRole}; DROP ROLE IF EXISTS {OperatorRole}; DROP ROLE IF EXISTS {OwnerRole}; DROP ROLE IF EXISTS {ControlOwnerRole}");
            await root.DisposeAsync();
        }
    }
}
