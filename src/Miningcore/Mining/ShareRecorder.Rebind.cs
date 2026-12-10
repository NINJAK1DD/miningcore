using System.Security.Cryptography;
using System.Text;
using Dapper;
using Miningcore.Extensions;
using Miningcore.Blockchain.Bitcoin.MergedMining;

namespace Miningcore.Mining;

public partial class ShareRecorder
{
    private static void CheckDurableArchive(ShareRecoveryImportState.ImportMarker marker,bool archiveExists)
    {
        if(marker.Phase >= ShareRecoveryImportState.ImportPhase.ArchiveDurable && !archiveExists)
            throw new InvalidDataException("Durable recovery archive is missing; preserve the source, marker and anchor");
    }
    // Explicit offline operation, never called on normal -rs or startup. A
    // physical backup copies the catalog: only the operator can attest lineage.
    private async Task<string> RebindRecoveryLedgerAsync(string filename,bool configured,
        IShareRecoveryPathOwnership ownership,ShareRecoveryImportState state,
        ShareRecoveryImportState.ImportMarker marker,string approval,bool fresh=false)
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
        CheckDurableArchive(marker,archive!=null);
        var stream=source ?? archive;
        await ValidateCommittedRecoveryFileAsync(stream,filename,marker,configured,
            marker.Phase<ShareRecoveryImportState.ImportPhase.AnchorRetirementAuthorised);
        var sourceOrigins=new RecoveryJournalOrigins();
        var obligations=new RecoveryJournalOrigins.Obligations();
        var legacyScopes=new HashSet<char>();
        var beamPools=new HashSet<string>(StringComparer.Ordinal);
        stream.Position=0;
        using(var reader=new StreamReader(stream,Encoding.UTF8,true,4096,true))
            await ProcessRecoveryRecordsAsync(reader,batch=>{
                foreach(var share in batch)
                {
                    sourceOrigins.Add(share.RecoveryOriginLedger);
                    obligations.Observe(share);
                    if(share.BeamJournalOutcome.HasValue) beamPools.Add(share.PoolId);
                    if(ShareAccounting.HasPpsLiability(share) || share.RecoveryOriginLedger is {} old && !old.Contains('|'))
                        legacyScopes.Add(RecoveryJournalOrigins.FinancialScope(share));
                }
                return Task.CompletedTask;
            },false);
        var priorOrigins=marker.Origins ?? sourceOrigins.Binding;
        var beam=marker.Ledger.StartsWith("beam:",StringComparison.Ordinal);
        if(beam) legacyScopes.Add('b');
        if(!obligations.FinancialCovered((priorOrigins?.Split(':')[0] ?? "").Concat(legacyScopes)))
            legacyScopes.Add(obligations.Required);
        var result=await cf.RunTx(async (con,tx) =>
        {
            if(sourceOrigins.HasMergedSource)
                await Persistence.Postgres.Repositories.WalletLedger.PinMergedApprovalAsync(con,tx,
                    clusterConfig.Persistence?.Postgres?.MergedMiningLedger,MergedRecoveryScope(obligations),default);
            var ledger=await shareRepo.GetRecoveryLedgerAsync(con,beam,default);
            await shareRepo.PinRecoveryLedgerAsync(con,tx,default,ledger);
            var origins=await RecoveryJournalOrigins.DestinationAsync(shareRepo,con,tx,priorOrigins,legacyScopes);
            if(priorOrigins!=null && origins==null)
                throw new InvalidDataException("Cannot verify the required recovery scopes on this destination; preserve source and marker");
            if(ledger==marker.Ledger && origins==priorOrigins) throw new InvalidDataException("Already bound to this live ledger; use ordinary -rs");
            var matching=await shareRepo.HasMatchingRecoveryImportAsync(con,marker.FileHash,Path.GetFileName(filename),
                marker.RecordCount,default,ledger);
            if(!matching)
            {
                if(marker.RequireManifest || marker.Phase!=ShareRecoveryImportState.ImportPhase.Pending ||
                    await con.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM ONLY share_recovery_imports WHERE filehash=@FileHash)",marker,tx))
                    throw new InvalidDataException("Recovery manifest missing or contradictory; refusing rebind");
                stream.Position=0;
                if(beamPools.Count!=0)
                    await blockRepo.LockRecoveryIntakeAsync(con,tx,beamPools.ToArray(),true);
                using var reader=new StreamReader(stream,Encoding.UTF8,true,4096,true);
                int scanned=0;
                await ProcessRecoveryRecordsAsync(reader,async batch =>
                {
                    var ordinary=new List<Blockchain.Share>();
                    foreach(var s in batch)
                    {
                        if(!s.BeamJournalOutcome.HasValue)
                        {
                            if(s.BlockOnly && s.IsBlockCandidate && s.WinningAccountingId.HasValue &&
                                s.BlockType is ("auxpow" or "auxpow-claim" or "merged-parent" or "merged-parent-uncertain") &&
                                await HasExactMergedReservationAsync(con,tx,s))
                                continue; // An outcome advances this existing row; it does not recreate its share.
                            ordinary.Add(s);
                            continue;
                        }
                        var original=s.SnapshotForBeamReceipt();
                        original.BeamJournalOutcome=null;
                        var record=Newtonsoft.Json.JsonConvert.SerializeObject(original,jsonSerializerSettings);
                        var digest=RecordDigest(record);
                        var claim=BeamOutcomeClaim(original);
                        if(!await Persistence.Postgres.Repositories.BlockRepository.MatchesRebindReservationAsync(
                            con,tx,claim,record,digest,s.BeamJournalOutcome.Value) ||
                            await blockRepo.IsBeamProofDisputedAsync(con,tx,claim) ||
                            !await blockRepo.CanClearBeamCreditAsync(con,tx,claim,digest) &&
                            await con.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM blocks WHERE poolid=@PoolId AND blockheight=@height)",
                                new {claim.PoolId,height=checked((long)claim.BlockHeight)},tx))
                            throw new InvalidDataException("Beam outcome lacks an exact, consistent reservation; refusing rebind");
                    }
                    var rows=ordinary.SelectMany(s=>new[]{s,s.PairedShare}).Where(s=>s!=null).ToArray();
                    var ids=rows.Where(s=>!string.IsNullOrEmpty(s.AccountingId))
                        .Select(s=>ShareAccounting.ParseCanonicalId(s.AccountingId)).Distinct().ToArray();
                    // Legacy ordinary installations may not have accounting tables.
                    if(await con.ExecuteScalarAsync<bool>(@"WITH input AS (
                        SELECT * FROM unnest(@pools::text[],@heights::bigint[],@miners::text[],@times::timestamptz[],@candidates::bool[])
                        AS i(poolid,blockheight,miner,created,candidate))
                        SELECT EXISTS(SELECT FROM shares JOIN input USING(poolid,blockheight,miner,created))
                            OR EXISTS(SELECT FROM blocks JOIN input USING(poolid,blockheight) WHERE input.candidate)",
                        new {pools=rows.Select(s=>s.PoolId).ToArray(),heights=rows.Select(s=>checked((long)s.BlockHeight)).ToArray(),
                            miners=rows.Select(s=>s.Miner).ToArray(),times=rows.Select(s=>s.Created).ToArray(),
                            candidates=rows.Select(s=>s.IsBlockCandidate).ToArray()},tx) ||
                        (ids.Length!=0 && await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(
                            SELECT FROM share_accounting_groups WHERE accountingid=ANY(@ids))",new {ids},tx)))
                        throw new InvalidDataException("Possible prior share, block or accounting credit; refusing rebind");
                    var prior=scanned;
                    scanned+=batch.Count;
                    if(scanned/10000!=prior/10000) Console.WriteLine($"Recovery records checked: {scanned}");
                },true);
            }
            return (Ledger:ledger,Manifest:matching,Origins:origins);
        });
        var evidence=result.Manifest ? "manifest-present" : "manifest-absent";
        var token=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            ShareRecoveryFatalState.ComputeRecoveryPathHash(filename),marker.FileHash,marker.RecordCount,marker.Phase,
            marker.Ledger,result.Ledger,evidence,priorOrigins,result.Origins))));
        if(approval=="inspect")
        {
            foreach(var stamp in sourceOrigins.Stamps) Console.WriteLine($"Recorded journal origin: {stamp}");
            if(priorOrigins != null) Console.WriteLine($"Financial scope binding: old={priorOrigins}, destination={result.Origins}");
            Console.WriteLine($"Recovery rebind inspection: phase={marker.Phase}, {evidence}, old={marker.Ledger}, destination={result.Ledger}, confirmation={token}");
            return filename;
        }
        if(!string.Equals(token,approval,StringComparison.Ordinal))
            throw new InvalidDataException("Rebind confirmation does not match the inspected evidence");
        ownership.EnsureJournalPathIsExclusive();
        if(fresh)
        {
            if(state.TryRead()!=null) throw new InvalidDataException("Recovery marker changed since inspection");
            marker=state.Begin(marker.FileHash,marker.RecordCount,marker.ArchiveFilename,marker.TerminalSequence,
                marker.TerminalDigest,marker.TerminalAnchorRequired,marker.Ledger,marker.Origins);
        }
        state.Rebind(marker,result.Ledger,evidence,token,result.Origins);
        Console.WriteLine("Recovery ledger rebind recorded. No shares imported or retired. Resume with ordinary -rs.");
        return filename;
    }

    private static async Task<bool> HasExactMergedReservationAsync(System.Data.IDbConnection con,System.Data.IDbTransaction tx,Blockchain.Share s)
    {
        var matches=(await con.QueryAsync<(string Type,string Marker,bool Exact)>(@"SELECT type,transactionconfirmationdata,
            coalesce(status='pending' AND winningaccountingid=@WinningAccountingId AND hash=@BlockHash AND miner=@Miner AND created=@Created,false)
            FROM blocks WHERE poolid=@PoolId AND blockheight=@height LIMIT 2 FOR SHARE",
            new{s.PoolId,height=checked((long)s.BlockHeight),s.WinningAccountingId,s.BlockHash,s.Miner,s.Created},tx)).ToArray();
        if(matches.Length==0)
        {
            if(RecoveryJournalOrigins.IsMerged(s.RecoveryOriginLedger) &&
                !AuxPowBlockConfirmation.IsReservation(s.TransactionConfirmationData))
                throw new InvalidDataException("Required merged reservation is absent; refusing rebind");
            return false;
        }
        if(matches is not [{ Exact:true }]) throw new InvalidDataException("Merged outcome conflicts with existing block; refusing rebind");
        var (type,marker,_)=matches[0];
        var aux=type=="auxpow-claim";
        var payload=AuxPowBlockConfirmation.IsReservation(marker) ? marker[AuxPowBlockConfirmation.ReservationPrefix.Length..] : null;
        string hash=null;
        var valid=aux ? AuxPowBlockConfirmation.TryGetClaim(payload,out hash,out var header,out _) &&
            Stratum.ProofHex.IsExact(header,160) && AuxPowBlockConfirmation.WinningProofId(header)==s.WinningAccountingId :
            type=="merged-parent-uncertain" && AuxPowBlockConfirmation.TryGetParentUncertain(payload,out hash,out _);
        if(!valid || !Stratum.ProofHex.IsExact(s.BlockHash,64) || !string.Equals(hash,s.BlockHash,StringComparison.OrdinalIgnoreCase) ||
            !(s.BlockType==type && (s.TransactionConfirmationData==payload ||
                s.TransactionConfirmationData==AuxPowBlockConfirmation.RejectionPrefix+marker) ||
              aux && s.BlockType=="auxpow" && AuxPowBlockConfirmation.TryGetPendingBlockHash(s.TransactionConfirmationData,out var accepted) &&
                string.Equals(accepted,s.BlockHash,StringComparison.OrdinalIgnoreCase) ||
              !aux && s.BlockType=="merged-parent" && Stratum.ProofHex.IsExact(s.TransactionConfirmationData,64)) ||
            !await con.ExecuteScalarAsync<bool>(@"SELECT count(*)=1 FROM shares WHERE poolid=@PoolId AND miner=@Miner AND
                blockheight=@height AND created=@Created AND accountingid=@WinningAccountingId AND accountingrole=ANY(@roles)",
                new{s.PoolId,s.Miner,height=checked((long)s.BlockHeight),s.Created,s.WinningAccountingId,roles=aux?new[]{3}:new[]{1,2}},tx))
            throw new InvalidDataException("Merged outcome lacks its exact pending reservation and winning share; refusing rebind");
        return true;
    }
}
