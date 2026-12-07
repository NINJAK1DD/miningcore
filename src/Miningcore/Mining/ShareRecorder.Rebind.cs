using System.Security.Cryptography;
using System.Text;
using Dapper;
using Miningcore.Extensions;

namespace Miningcore.Mining;

public partial class ShareRecorder
{
    // Explicit offline operation, never called on normal -rs or startup. A
    // physical backup copies the catalog: only the operator can attest lineage.
    private async Task<string> RebindRecoveryLedgerAsync(string filename,bool configured,
        IShareRecoveryPathOwnership ownership,ShareRecoveryImportState state,
        ShareRecoveryImportState.ImportMarker marker,string approval)
    {
        if(marker?.Ledger == null || !(marker.Ledger.StartsWith("shares:",StringComparison.Ordinal) ||
            marker.Ledger.StartsWith("beam:",StringComparison.Ordinal)))
            throw new InvalidDataException("A scoped import marker is required; preserve the evidence");
        ownership.EnsureJournalPathIsExclusive();
        using var source=ownership.TryOpenRecoveryEntry(filename,FileAccess.Read,FileShare.Read,
            FileOptions.SequentialScan,"Rebind source");
        using var archive=ownership.TryOpenRecoveryEntry(marker.ArchiveFilename,FileAccess.Read,FileShare.Read,
            FileOptions.SequentialScan,"Rebind archive");
        if((source==null)==(archive==null) || (source==null && marker.Phase==ShareRecoveryImportState.ImportPhase.Pending))
            throw new InvalidDataException("Missing or contradictory recovery source/archive evidence");
        var stream=source ?? archive;
        await ValidateCommittedRecoveryFileAsync(stream,filename,marker,configured,
            marker.Phase<ShareRecoveryImportState.ImportPhase.AnchorRetirementAuthorised);
        var beam=marker.Ledger.StartsWith("beam:",StringComparison.Ordinal);
        var result=await cf.RunTx(async (con,tx) =>
        {
            var ledger=await shareRepo.GetRecoveryLedgerAsync(con,beam,default);
            await shareRepo.PinRecoveryLedgerAsync(con,tx,default,ledger);
            if(ledger==marker.Ledger) throw new InvalidDataException("Already bound to this live ledger; use ordinary -rs");
            var matching=await shareRepo.HasMatchingRecoveryImportAsync(con,marker.FileHash,Path.GetFileName(filename),
                marker.RecordCount,default,ledger);
            if(!matching)
            {
                if(marker.RequireManifest || marker.Phase!=ShareRecoveryImportState.ImportPhase.Pending ||
                    await con.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM share_recovery_imports WHERE filehash=@FileHash)",marker,tx))
                    throw new InvalidDataException("Recovery manifest missing or contradictory; refusing rebind");
                stream.Position=0;
                using var reader=new StreamReader(stream,Encoding.UTF8,true,4096,true);
                await ProcessRecoveryRecordsAsync(reader,async batch =>
                {
                    foreach(var root in batch)
                    {
                        foreach(var share in new[]{root,root.PairedShare}.Where(s=>s!=null))
                        {
                            // Conservative collision check. Do not infer that existing rows
                            // are safe duplicates, or try to repair a partial restore here.
                            if(await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM shares
                                WHERE poolid=@PoolId AND blockheight=@BlockHeight AND miner=@Miner AND created=@Created)
                                OR (@IsBlockCandidate AND EXISTS(SELECT FROM blocks WHERE poolid=@PoolId AND blockheight=@BlockHeight))",
                                new {share.PoolId,share.BlockHeight,share.Miner,share.Created,share.IsBlockCandidate},tx) ||
                               (share.AccountingId!=null && await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(
                                SELECT FROM share_accounting_groups WHERE accountingid=CAST(@AccountingId AS uuid))",new {share.AccountingId},tx)))
                                throw new InvalidDataException("Possible prior share, block or accounting credit; refusing rebind");
                        }
                    }
                },true);
            }
            return (Ledger:ledger,Manifest:matching);
        });
        var evidence=result.Manifest ? "manifest-present" : "manifest-absent";
        var token=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            ShareRecoveryFatalState.ComputeRecoveryPathHash(filename),marker.FileHash,marker.RecordCount,marker.Phase,
            marker.Ledger,result.Ledger,evidence))));
        if(approval=="inspect")
        {
            Console.WriteLine($"Recovery rebind inspection: phase={marker.Phase}, {evidence}, old={marker.Ledger}, destination={result.Ledger}, confirmation={token}");
            return filename;
        }
        if(!string.Equals(token,approval,StringComparison.Ordinal))
            throw new InvalidDataException("Rebind confirmation does not match the inspected evidence");
        ownership.EnsureJournalPathIsExclusive();
        state.Rebind(marker,result.Ledger,evidence,token);
        Console.WriteLine("Recovery ledger rebind recorded. No shares imported or retired. Resume with ordinary -rs.");
        return filename;
    }
}
