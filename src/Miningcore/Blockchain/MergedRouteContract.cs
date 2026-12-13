using System.Data;
using Dapper;
using Miningcore.Persistence.Postgres.Repositories;
using ProtoBuf;

namespace Miningcore.Blockchain;

internal sealed class MergedEntitlementException(string message) : LedgerVerificationException(message);

[ProtoContract]
internal sealed record MergedRouteContract
{
    [ProtoMember(1)] public string Parent { get; init; }
    [ProtoMember(2)] public string Auxiliary { get; init; }
    [ProtoMember(3)] public int Revision { get; init; }
    [ProtoMember(4)] public bool RequireAuxAddress { get; init; }
    [ProtoMember(5)] public string ParentScheme { get; init; }
    [ProtoMember(6)] public string AuxiliaryScheme { get; init; }

    public bool Matches(Share share) => share.BlockOnly ? share.BlockType switch {
        "merged-parent" or "merged-parent-uncertain" => share.PoolId==Parent,
        "auxpow" or "auxpow-claim" => share.PoolId==Auxiliary,
        _=>false } : share.PoolId==Parent && (share.PairedShare is {} paired ? paired.PoolId==Auxiliary :
            share.AccountingRole==ShareAccountingRole.Single && !RequireAuxAddress && AuxiliaryScheme=="SOLO");

    internal static async Task<bool> InstalledAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct) =>
        await con.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT pg_catalog.to_regnamespace('miningcore_route_control') IS NOT NULL",transaction:tx,cancellationToken:ct)) &&
        await con.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT miningcore_route_control.registered_v3('shares'::regclass,'blocks'::regclass)",transaction:tx,cancellationToken:ct));

    internal static async Task VerifyInstallationAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT miningcore_route_control.ready_v2('shares'::regclass::oid,'blocks'::regclass::oid)",transaction:tx,cancellationToken:ct)))
            throw new LedgerVerificationException("Merged route ledger or capture trigger differs from its installation; reconcile before resuming");
    }

    internal static async Task VerifySoloAsync(IDbConnection con,IDbTransaction tx,string parent,string auxiliary,CancellationToken ct)
    {
        if(!await InstalledAsync(con,tx,ct)) return;
        await VerifyInstallationAsync(con,tx,ct);
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT miningcore_route_control.uncommissioned_v1('shares'::regclass::oid,@parent,@auxiliary)
            """,new {parent,auxiliary},tx,cancellationToken:ct)))
            throw new LedgerVerificationException("Local SOLO policy conflicts with a commissioned merged route");
    }

    internal static async Task VerifySettlementAsync(IDbConnection con,IDbTransaction tx,Persistence.Model.Block block,string scheme)
    {
        if(block.MergedSoloEntitlement && scheme!="SOLO")
            throw new MergedEntitlementException("Merged SOLO finder entitlement cannot be settled by a different allocator");
        if(!await InstalledAsync(con,tx,default))
        {
            if(!block.MergedSoloEntitlement)
                throw new MergedEntitlementException("Merged settlement held: no recorded entitlement or commissioned round");
            return;
        }
        await VerifyInstallationAsync(con,tx,default);
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CASE WHEN @MergedSoloEntitlement THEN miningcore_route_control.captured_v3('shares'::regclass,'blocks'::regclass,@Id,@PoolId,true)
                ELSE miningcore_route_control.settlement_v1('shares'::regclass::oid,'blocks'::regclass::oid,@Id,@PoolId,@scheme) END
            """,new {block.Id,block.PoolId,block.MergedSoloEntitlement,scheme},tx)))
            throw new MergedEntitlementException("Merged settlement held: admitted round, commissioned route and payout scheme must agree");
    }

    internal static async Task<MergedRouteContract> HistoricalAsync(IDbConnection con,IDbTransaction tx,Share share,CancellationToken ct)
    {
        var route=await con.QuerySingleOrDefaultAsync<MergedRouteContract>(new CommandDefinition("""
            SELECT parent,auxiliary,revision,require_aux_address AS RequireAuxAddress,
                parent_scheme AS ParentScheme,auxiliary_scheme AS AuxiliaryScheme
            FROM miningcore_route_control.historical_v1('shares'::regclass::oid,@RecoveryOriginLedger,@ImportedRecordDigest)
            """,new {share.RecoveryOriginLedger,share.ImportedRecordDigest},tx,cancellationToken:ct));
        return route ?? throw new LedgerVerificationException("Unversioned refused merged receipt requires explicit historical approval on its original ledger");
    }

    public async Task PinAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        await VerifyInstallationAsync(con,tx,ct);
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT miningcore_route_control.verify_v1(pg_catalog.to_regclass('shares')::oid,
                @Parent,@Auxiliary,@Revision,@RequireAuxAddress,@ParentScheme,@AuxiliaryScheme)
            """,this,tx,cancellationToken:ct)))
            throw new LedgerVerificationException("Merged payout route differs from the commissioned ledger route; stop and reconcile both hosts before resuming");
    }
}
