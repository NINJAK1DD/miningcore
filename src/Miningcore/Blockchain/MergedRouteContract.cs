using System.Data;
using Dapper;
using Miningcore.Persistence.Postgres.Repositories;
using ProtoBuf;

namespace Miningcore.Blockchain;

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

    public async Task PinAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT miningcore_route_control.verify_v1(pg_catalog.to_regclass('shares')::oid,
                @Parent,@Auxiliary,@Revision,@RequireAuxAddress,@ParentScheme,@AuxiliaryScheme)
            """,this,tx,cancellationToken:ct)))
            throw new LedgerVerificationException("Merged payout route differs from the commissioned ledger route; stop and reconcile both hosts before resuming");
    }
}
