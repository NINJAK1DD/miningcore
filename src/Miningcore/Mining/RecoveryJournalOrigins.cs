using System.Data;
using System.Security.Cryptography;
using System.Text;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Persistence.Repositories;

namespace Miningcore.Mining;

// The file hash authenticates every stamp, including repeated ones. The marker
// separately binds the set of observed lease/scope pairs, independent of order.
internal sealed class RecoveryJournalOrigins
{
    private readonly SortedSet<string> stamps = new(StringComparer.Ordinal);
    internal IEnumerable<string> Stamps => stamps;
    internal string FirstLedger { get; private set; }
    internal string FirstBeamLedger { get; private set; }
    internal string Binding => stamps.Count == 0 ? null : Bind(stamps);

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static bool ValidBinding(string value)
    {
        var fields = value?.Split(':');
        return fields is {Length:2} && fields[0].Length > 0 &&
            string.Concat("abilmpr".Where(fields[0].Contains)) == fields[0] &&
            Stratum.ProofHex.IsExact(fields[1],64);
    }

    internal static bool IsMerged(string stamp) => stamp?.StartsWith("merged:",StringComparison.Ordinal)==true;
    internal bool HasMergedSource => stamps.Any(IsMerged);
    private static char Scope(string stamp) => IsMerged(stamp) ? 'm' : stamp.StartsWith("beam:",StringComparison.Ordinal) ? 'b' :
        stamp.Contains('|') ? stamp.Split('|')[1][0] : 'l';
    private static string Bind(SortedSet<string> values) =>
        string.Concat(values.Select(Scope).Distinct().Order()) + ":" + Hash(string.Join("\n",values));

    internal void Add(string stamp)
    {
        if(stamp == null) return;
        if(IsMerged(stamp))
        {
            if(!Stratum.ProofHex.IsExact(stamp[7..],64)) throw new InvalidDataException("Malformed merged ledger origin");
            stamps.Add(stamp);
            return;
        }
        // Historical sentinel: never matches a live digest; requires explicit reconciliation.
        if(stamp != "unverified")
        {
            var parts = stamp.Split('|');
            var root = parts[0];
            var beam=root.StartsWith("beam:",StringComparison.Ordinal);
            if(!(root.StartsWith("shares:unix-live:",StringComparison.Ordinal) || root.StartsWith("shares:tcp-live:",StringComparison.Ordinal) ||
                 root.StartsWith("beam:unix-live:",StringComparison.Ordinal) || root.StartsWith("beam:tcp-live:",StringComparison.Ordinal)) ||
                !Stratum.ProofHex.IsExact(root[(root.LastIndexOf(':')+1)..],64) || root.Count(c=>c==':')!=2 ||
                !(parts.Length == 1 && !beam || parts.Length == 3 && (beam ? parts[1]=="b" : parts[1] is "i" or "a" or "p") && Stratum.ProofHex.IsExact(parts[2],64)))
                throw new InvalidDataException("Malformed journal origin; preserve the recovery source");
            if(beam) FirstBeamLedger ??= root;
            else FirstLedger ??= root;
        }
        stamps.Add(stamp);
    }

    internal static string Stamp(string root, char scope,string relations) =>
        root + "|" + scope + "|" + Hash(relations ?? throw new InvalidDataException("Cannot prove the journal's financial relation identities"));

    internal static WalletLedger.Scope WalletScope(char scope) => scope switch {
        'i' => WalletLedger.Scope.Intake, 'a' => WalletLedger.Scope.AccountedIntake, 'p' => WalletLedger.Scope.Pps,
        _ => throw new InvalidDataException("Invalid journal financial scope") };

    internal static char FinancialScope(Blockchain.Share share) =>
        ShareAccounting.HasPpsLiability(share) ? 'p' :
        !share.BlockOnly && !string.IsNullOrEmpty(share.AccountingId) ? 'a' : 'i';

    // Keep the original stamps: deriving a destination obligation must never
    // replace a source assertion with whatever the current connection sees.
    internal sealed class Obligations
    {
        internal char Required { get; private set; }
        internal bool Beam { get; set; }
        internal bool MergedSource { get; private set; }

        internal void Observe(Blockchain.Share record)
        {
            MergedSource |= IsMerged(record.RecoveryOriginLedger);
            if(ShareAccounting.HasPpsLiability(record)) Required = 'p';
            else if(Required != 'p' && !record.BlockOnly && !string.IsNullOrEmpty(record.AccountingId)) Required = 'a';
            else if(Required == default && record.IsBlockCandidate && !record.BlockRecordEmitted) Required = 'i';
        }

        internal bool FinancialCovered(IEnumerable<char> scopes) => Required switch
        {
            'p' => scopes.Contains('p'),
            'a' => scopes.Any(c => c is 'p' or 'a'),
            'i' => scopes.Any(c => c is 'p' or 'a' or 'i' or 'b'),
            _ => true
        };
        internal bool Covered(string scopes) => (!Beam || scopes.Contains('b')) && (!MergedSource || scopes.Contains('m')) && FinancialCovered(scopes);
    }

    internal async Task<string> BindForImportAsync(IShareRepository shares, IDbConnection con, Obligations needed)
    {
        var values = new SortedSet<string>(stamps, StringComparer.Ordinal);
        if(needed.Beam && !values.Any(s => Scope(s)=='b'))
            values.Add(Stamp(await shares.GetRecoveryLedgerAsync(con,true,default),'b',
                await shares.GetRecoveryFinancialRelationsAsync(con,null,'b')));
        if(!needed.FinancialCovered(values.Select(Scope)))
            values.Add(Stamp(await shares.GetRecoveryLedgerAsync(con,false,default),needed.Required,
                await shares.GetRecoveryFinancialRelationsAsync(con,null,needed.Required)));
        if(values.All(s => Scope(s)=='l') && await shares.GetRecoveryPartitionRouteAsync(con,null) is {Length:>0} route)
            values.Add(Stamp(await shares.GetRecoveryLedgerAsync(con,false,default),'r',route));
        return values.Count==0 ? null : Bind(values);
    }

    internal static async Task RequireCoverageAsync(IShareRepository shares, IDbConnection con, IDbTransaction tx, string binding, Obligations needed)
    {
        var scopes=binding?.Split(':')[0] ?? "";
        if(!needed.Covered(scopes) || scopes.All(c=>c=='l') &&
            await shares.GetRecoveryPartitionRouteAsync(con,tx) is {Length:>0})
            throw new InvalidDataException("Older recovery marker lacks the required destination binding; preserve the evidence and explicitly reconcile before resuming");
    }

    internal static async Task<string> DestinationAsync(IShareRepository shares, IDbConnection con, IDbTransaction tx, string binding,
        IEnumerable<char> additionalScopes = null)
    {
        if(binding == null && !(additionalScopes?.Any() ?? false))
        {
            // Legacy unstamped records still acquire a destination route at import.
            var route=await shares.GetRecoveryPartitionRouteAsync(con,tx);
            if(string.IsNullOrEmpty(route)) return null;
            return Bind(new(StringComparer.Ordinal) { Stamp(await shares.GetRecoveryLedgerAsync(con,false,default),'r',route) });
        }
        if(binding != null && !ValidBinding(binding)) throw new InvalidDataException("Malformed journal origin binding");
        var root = await shares.GetRecoveryLedgerAsync(con,false,default);
        var values = new SortedSet<string>(StringComparer.Ordinal);
        var scopes = binding == null ? "" : binding[..binding.IndexOf(':')];
        foreach(var scope in scopes.Concat(additionalScopes ?? []).Distinct().Order())
        {
            if(scope=='m')
                values.Add("merged:"+await shares.GetRecoveryFinancialRelationsAsync(con,tx,'m'));
            else if(scope=='r')
            {
                if(await shares.GetRecoveryPartitionRouteAsync(con,tx) is not {} route) return null;
                values.Add(Stamp(root,'r',route));
            }
            else if(scope=='l') values.Add(root);
            else
            {
                var ids=await shares.GetRecoveryFinancialRelationsAsync(con,tx,scope);
                // Preflight can retain the original binding in a pending marker even
                // when this destination lacks a table. Never approve such a rebind.
                if(ids==null && tx==null) return null;
                values.Add(Stamp(scope=='b' ? await shares.GetRecoveryLedgerAsync(con,true,default) : root,scope,ids));
            }
        }
        return Bind(values);
    }
}
