using Dapper;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;

internal static class SocketLedgerProbe
{
    internal static async Task<int> RunAsync(string alias, string original, string copy, string expected)
    {
        static string Settings(string host) => new NpgsqlConnectionStringBuilder {
            Host=host, Database="postgres", Username="miningcore", Port=5432 }.ConnectionString;
        // A short socket pathname is usable even if its physical directory name
        // exceeds the kernel's byte (not character) limit. Ordinary traffic must
        // still connect; a pinned operation must explain the failure without paths.
        var parent=Path.GetDirectoryName(alias)!;
        var longDir=Directory.CreateDirectory(Path.Combine(parent,new string('é',52))).FullName;
        var shortAlias=Path.Combine(parent,"short");
        Directory.CreateSymbolicLink(shortAlias,longDir);
        File.CreateSymbolicLink(Path.Combine(longDir,".s.PGSQL.5432"),Path.Combine(original,".s.PGSQL.5432"));
        var ordinary=new PgConnectionFactory(Settings(shortAlias));
        using(var con=await ordinary.OpenConnectionAsync())
            if(await con.ExecuteScalarAsync<int>("SELECT 1")!=1) return 6;
        foreach(var dedicated in new[]{false,true})
        {
            try
            {
                using var con=dedicated ? await ordinary.OpenDedicatedConnectionAsync(default)
                    : await new PgConnectionFactory(Settings(shortAlias),pinRecoverySocket:true).OpenConnectionAsync();
                return 7;
            }
            catch(PostgresConnectionException ex) when(ex.Category==PostgresConnectFailure.PinnedSocketPathTooLong &&
                ex.Message.Contains("shorter real socket directory") && !ex.Message.Contains(parent) && ex.InnerException==null) { }
        }
        var factory=new PgConnectionFactory(Settings(alias), pinRecoverySocket:true);
        var repository=new ShareRepository(null);
        using(var attached=await factory.OpenConnectionAsync())
        {
            // Alias currently targets the physical copy. Redirect while the backend lives.
            if(((NpgsqlConnection)attached).Host!=copy) return 1;
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias,original);
            if(await repository.GetRecoveryLedgerAsync(attached,false,default)==expected) return 2;
            try { await repository.GetRecoveryLedgerAsync(attached,false,default,legacy:true); return 5; }
            catch(InvalidDataException) { /* v3 cannot authenticate a redirected alias */ }
            using var tx=attached.BeginTransaction();
            try
            {
                await repository.TryRegisterRecoveryImportAsync(attached,tx,new string('a',64),"fixture",1,default,expected);
                return 3;
            }
            catch(InvalidDataException) { tx.Rollback(); }
        }
        // Logical reopen must not rent the idle copy connector from the alias's old pool.
        using var reopened=await factory.OpenConnectionAsync();
        if(await repository.GetRecoveryLedgerAsync(reopened,false,default)!=expected) return 4;

        // Compute a real pre-v4 endpoint digest with a raw, historically opened connection.
        using var old=new NpgsqlConnection(Settings(Path.Combine(original,"..",Path.GetFileName(original))));
        await old.OpenAsync();
        Console.WriteLine(await old.ExecuteScalarAsync<string>(@"SELECT encode(sha256(convert_to(jsonb_build_array(
            @endpoint::text,current_database(),(SELECT oid::text FROM pg_database WHERE datname=current_database()),
            'public'::regnamespace::oid::text,'shares'::regclass::oid::text,'share_recovery_imports'::regclass::oid::text,
            to_regclass('beam_proof_claims')::oid::text)::text,'UTF8')),'hex')",new {endpoint=old.DataSource}));
        return 0;
    }
}
