using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Xunit;
using Dapper;
using Npgsql;

namespace Miningcore.Tests.Util.Postgres;

// Test-only cleanup: attempt every restoration, and report cleanup failures alongside
// the original test failure rather than replacing it or silently passing a damaged fixture.
internal static class PostgresTestCleanup
{
    internal static async Task DropRecoveryAuditAsync(NpgsqlConnection db, string schema,string retiringAppRole=null)
    {
        await db.ExecuteAsync("ROLLBACK; RESET SESSION AUTHORIZATION; RESET ROLE");
        // A fresh-schema fixture grants its disposable reader access outside
        // the fixture namespace. Remove just those ACLs, never the shared store.
        if(retiringAppRole!=null && await db.ExecuteScalarAsync<bool>(@"SELECT to_regrole(@role) IS NOT NULL
            AND to_regclass('miningcore_beam_control.decisions') IS NOT NULL",new {role=retiringAppRole}))
        {
            var reader=new NpgsqlCommandBuilder().QuoteIdentifier(retiringAppRole);
            await db.ExecuteAsync($"REVOKE ALL ON ALL TABLES IN SCHEMA miningcore_beam_control FROM {reader}; REVOKE ALL ON ALL FUNCTIONS IN SCHEMA miningcore_beam_control FROM {reader}; REVOKE ALL ON SCHEMA miningcore_beam_control FROM {reader}");
        }
        var relation = await db.ExecuteScalarAsync<long?>(
            "SELECT to_regclass(@table)::oid::bigint", new { table = schema + ".payout_manager_ownership" });
        if(relation.HasValue)
            await db.ExecuteAsync($"DROP SCHEMA IF EXISTS miningcore_audit_{relation.Value} CASCADE");
    }

    internal static async Task RunAsync(Func<Task> body, params Func<Task>[] cleanup)
    {
        var errors = new List<Exception>();
        var bodyError = await Record.ExceptionAsync(body);
        if(bodyError != null)
            errors.Add(bodyError);
        foreach(var action in cleanup)
        {
            var error = await Record.ExceptionAsync(action);
            if(error != null)
                errors.Add(error);
        }
        if(errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if(errors.Count > 1)
            throw new AggregateException("PostgreSQL test and cleanup failures (original failure first)", errors);
    }
}
