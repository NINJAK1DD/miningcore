using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Persistence.Model;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamConfirmationTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public void OnlyCreditedOrUnresolvedProofsProtectRetiredPuzzle(bool releaseAfterRetirement,bool keepOther)
    {
        using var history=new BeamProofHistory();
        var puzzle=BeamProofHistory.Input(2,"ab");
        var round=history.Observe(100,puzzle);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted,history.Check(round,puzzle,"refused",true));
        if(keepOther) Assert.Equal(BeamConstants.BeamRpcShareAccepted,history.Check(round,puzzle,"credited",true));
        if(!releaseAfterRetirement) history.ReleaseUnadmitted(round,puzzle,"refused",null);
        history.Observe(108,BeamProofHistory.Input(2,"cd"));
        if(releaseAfterRetirement) history.ReleaseUnadmitted(round,puzzle,"refused",null);
        if(keepOther) Assert.Throws<RetiredBeamPuzzleException>(()=>history.Observe(100,puzzle));
        else Assert.Equal(BeamConstants.BeamRpcShareAccepted,history.Check(history.Observe(100,puzzle),puzzle,"refused",true));
    }

    [Theory]
    [InlineData("match", BlockStatus.Confirmed, 1)]
    [InlineData("different", BlockStatus.Orphaned, 1)]
    [InlineData("missing", BlockStatus.Pending, 0)]
    [InlineData("truncated", BlockStatus.Pending, 0)]
    [InlineData("wrong-height", BlockStatus.Pending, 0)]
    [InlineData("tip-behind", BlockStatus.Pending, 0)]
    [InlineData("explorer-reorg", BlockStatus.Pending, 1)]
    [InlineData("legacy-match", BlockStatus.Confirmed, 1)]
    [InlineData("legacy-mismatch", BlockStatus.Orphaned, 1)]
    public async Task MatureCandidateRequiresPositiveWalletAndRewardIdentity(string scenario, BlockStatus expected, int reads)
    {
        var proof = new string('a', BeamConstants.SolutionSize + BeamConstants.NonceSize);
        var block = new Block { Status = BlockStatus.Pending, BlockHeight = 100, Hash = proof,
            Type = BeamConstants.UncertainBlockType, TransactionConfirmationData = "100" };
        var header = new GetBlockHeaderResponse { Height = 100, BlockHash = new string('b', 64), Pow = proof.ToUpperInvariant() + "11223344" };
        ulong tip = 340;
        switch(scenario)
        {
            case "different": header.Pow = new string('c', proof.Length) + "11223344"; break;
            case "missing": header.Pow = null; break;
            case "truncated": header.Pow = proof[..^2]; break;
            case "wrong-height": header.Height--; break;
            case "tip-behind": tip = 99; break;
            case "legacy-match":
            case "legacy-mismatch":
                block.Hash = null;
                block.TransactionConfirmationData = scenario == "legacy-match" ?
                    Convert.ToHexString(SHA256.HashData(Convert.FromHexString(proof[..BeamConstants.SolutionSize]))) : new string('0',64);
                break;
        }
        var calls = 0;
        var changed = await BeamPayoutHandler.ClassifyCandidateAsync(block, tip, header, () =>
        {
            calls++;
            return Task.FromResult(new GetBlockResponse { Height = 100,
                Hash = scenario == "explorer-reorg" ? new string('d',64) : header.BlockHash, Subsidy = 100000000 });
        });
        Assert.Equal(reads, calls);
        Assert.Equal(expected, block.Status);
        Assert.Equal(expected != BlockStatus.Pending, changed);
        Assert.Equal(expected == BlockStatus.Confirmed ? 1m : 0m, block.Reward);
        Assert.Equal(expected == BlockStatus.Confirmed, block.NotifyBlockFoundOnUpdate);
        if(expected == BlockStatus.Confirmed) Assert.Null(block.Type);
    }

    [Fact]
    public async Task ExplorerDisagreementDefersOrphanUntilBothSourcesAgree()
    {
        var proof = new string('a', BeamConstants.SolutionSize + BeamConstants.NonceSize);
        var block = new Block { Status = BlockStatus.Pending, BlockHeight = 100, Hash = proof, Type = BeamConstants.UncertainBlockType };
        var header = new GetBlockHeaderResponse { Height = 100, BlockHash = new string('b', 64), Pow = proof + "00000000" };
        Task<GetBlockResponse> NoRead() => throw new InvalidOperationException("immature proof fetched a reward");
        foreach(var matches in new[]{true, false})
        {
            header.Pow = (matches ? proof : new string('c', proof.Length)) + "00000000";
            Assert.Equal(matches, await BeamPayoutHandler.ClassifyCandidateAsync(block,
                BeamPayoutHandler.CorroboratedTip(340, 101), header, NoRead));
            Assert.Equal(BlockStatus.Pending, block.Status);
            Assert.Equal(0m, block.Reward);
        }
        header.Pow = proof + "00000000";
        Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(block, 220, header, NoRead));
        Assert.Equal(0.5, block.ConfirmationProgress);
        Assert.False(block.NotifyBlockConfirmationProgressOnUpdate);
        header.Pow = new string('c', proof.Length) + "00000000";
        Assert.False(await BeamPayoutHandler.ClassifyCandidateAsync(block, 221, header, NoRead));
        var explorer = new GetBlockResponse { Height = 100, Hash = new string('d', 64) };
        Assert.False(await BeamPayoutHandler.ClassifyCandidateAsync(block, 400, header, () => Task.FromResult(explorer)));
        Assert.Equal(BlockStatus.Pending, block.Status);
        Assert.Equal(proof, block.Hash);
        explorer.Hash = header.BlockHash;
        Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(block, 401, header, () => Task.FromResult(explorer)));
        Assert.Equal(BlockStatus.Orphaned, block.Status);
    }

    [Fact]
    public async Task UnavailableObservationDoesNotHideOtherCandidatesOrSwallowCancellation()
    {
        var blocks = new[] { new Block { Status = BlockStatus.Pending, BlockHeight = 100 },
            new Block { Status = BlockStatus.Pending, BlockHeight = 101 },
            new Block { Status = BlockStatus.Pending, BlockHeight = 90 } };
        var failures = 0;
        var (changed, overdue) = await BeamPayoutHandler.ClassifyObservedBlocksAsync(blocks, 400, b =>
        {
            if(b == blocks[0]) throw new System.Net.Http.HttpRequestException();
            if(b == blocks[1]) return Task.FromResult(false);
            b.Status = BlockStatus.Confirmed;
            return Task.FromResult(true);
        }, _ => failures++, default);
        Assert.Same(blocks[2], Assert.Single(changed));
        Assert.Equal(1, failures);
        Assert.Equal(1, overdue);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BeamPayoutHandler.ClassifyObservedBlocksAsync(blocks,
            400, _ => throw new InvalidOperationException(), _ => failures++, new System.Threading.CancellationToken(true)));
    }

    [Fact]
    public void PhysicalProofHistoryIsBoundedAndNeverReopensExpiredWork()
    {
        var warnings = 0;
        using var history = new BeamProofHistory(1, _ => warnings++);
        var key = BeamProofHistory.Key(2, "ab", "cd", "ef");
        Assert.Equal(key, BeamProofHistory.Key(2, "AB", "CD", "EF"));
        Assert.NotEqual(key, BeamProofHistory.Key(1, "ab", "cd", "ef"));
        var input = BeamProofHistory.Input(2, "ab");
        var fork = BeamProofHistory.Input(2, "01");
        var next = BeamProofHistory.Key(2, "ab", "00", "ff");
        var old = history.Observe(100, input);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(old, input, key, true));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(old, input, next, false));
        Assert.Equal(BeamConstants.BeamRpcCapacityRejected, history.Check(old, input, next, true));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(old, input, next, true, true));
        Assert.Equal(BeamConstants.BeamRpcDuplicateShare, history.Check(old, input, next, true, true));
        Assert.Equal(1, warnings);
        var tip = history.Observe(108, fork);
        Assert.Equal(BeamConstants.BeamRpcExpired, history.Check(old, input, key, true));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(tip, fork, next, true));
        Assert.Throws<RetiredBeamPuzzleException>(() => history.Observe(100, input));
        var malformed = new BeamJob { ProofHistory = history };
        Assert.Throws<ArgumentOutOfRangeException>(() => malformed.Init(new BeamBlockTemplate {
            Input = new string('1',64), Height = 100, PowType = 2, PackedDifficulty = -1 }, "3",
            new Miningcore.Configuration.PoolConfig { Template = new Miningcore.Configuration.BeamCoinTemplate() },
            new Miningcore.Configuration.ClusterConfig(), new Miningcore.Tests.Util.MockMasterClock(), new Miningcore.Native.BeamHash()));
        Assert.Same(tip, history.Observe(108, fork));
        Assert.Equal(BeamConstants.BeamRpcDuplicateShare, history.Check(tip, fork, next, true));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(tip, fork, key, false));
        var replacementInput = BeamProofHistory.Input(2, "02");
        var replacement = history.Observe(100, replacementInput);
        Assert.Equal(BeamConstants.BeamRpcExpired, history.Check(tip, fork, key, false));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(replacement, replacementInput, key, true));
        history.Dispose();
        Assert.Throws<ObjectDisposedException>(() => history.Observe(101, replacementInput));
        Assert.Equal(BeamConstants.BeamRpcExpired, history.Check(replacement, replacementInput, key, false));
    }

    [Fact]
    public void FullReplayArchiveRefusesEvictionWithoutChangingLiveCredit()
    {
        using var history = new BeamProofHistory(archiveCapacity: 1);
        var a = BeamProofHistory.Input(2, "ab");
        var b = BeamProofHistory.Input(2, "cd");
        var c = BeamProofHistory.Input(2, "ef");
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(history.Observe(10, a), a, "1", true));
        var live = history.Observe(18, b);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(live, b, "2", true));
        Assert.True(Assert.Throws<BeamArchiveFullException>(() => history.Observe(26, c)).FirstRefusal);
        Assert.Throws<RetiredBeamPuzzleException>(() => history.Observe(2000, a));
        Assert.Equal(BeamConstants.BeamRpcDuplicateShare, history.Check(live, b, "2", false));
        history.ObserveExplorerTip(1450); // exactly 1,440 blocks: still protected
        Assert.False(Assert.Throws<BeamArchiveFullException>(() => history.Observe(1451, c)).FirstRefusal);
        history.ObserveExplorerTip(1451);
        Assert.True(history.Observe(1452, c).Active);
        Assert.Throws<RetiredBeamPuzzleException>(() => history.Observe(1453, b));
    }

    [Fact]
    public void RetiringTwoHeightsArchivesOnePhysicalPuzzle()
    {
        int warnings = 0;
        using var history = new BeamProofHistory(archiveCapacity: 1, archivePressure: () => warnings++);
        var puzzle = BeamProofHistory.Input(2, "ab");
        foreach(var height in new ulong[]{10, 11})
            Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(history.Observe(height, puzzle), puzzle, height.ToString(), true));
        Assert.True(history.Observe(20, BeamProofHistory.Input(2, "cd")).Active);
        Assert.Throws<RetiredBeamPuzzleException>(() => history.Observe(21, puzzle));
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void CandidateOverflowIsBoundedWithoutForgettingAcceptedProofs()
    {
        var warnings = new List<ulong>();
        using var history = new BeamProofHistory(1, candidateCapacity: 2, candidatePressure: warnings.Add);
        var puzzle = BeamProofHistory.Input(2, "ab");
        var round = history.Observe(10, puzzle);
        for(var i = 0; i < 1024; i++)
            Assert.Equal(i < 3 ? BeamConstants.BeamRpcShareAccepted : BeamProofHistory.CandidateCapacityRejected,
                history.Check(round, puzzle, i.ToString(), true, true));
        Assert.Single(round.Proofs);
        Assert.Equal(2, round.Overflow.Count);
        Assert.Equal(10UL, Assert.Single(warnings));
        Assert.Equal(BeamConstants.BeamRpcDuplicateShare, history.Check(round, puzzle, "1", true, true));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(history.Observe(11, puzzle), puzzle, "fresh", true, true));
    }

    [Fact]
    public void OrdinaryQuotaIsPerIssuedPrefixButPhysicalDuplicatesAreGlobal()
    {
        using var history = new BeamProofHistory(32);
        var puzzle = BeamProofHistory.Input(2, "ab");
        var round = history.Observe(100, puzzle);
        short Record(string key, string prefix, bool candidate = false) =>
            history.Check(round, puzzle, key, true, candidate, prefix);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, Record("first","ab"));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, Record("second","AB"));
        Assert.Equal(BeamConstants.BeamRpcCapacityRejected, Record("third","ab"));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, Record("fourth","cd"));
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, Record("third","ab",true));
        Assert.Equal(BeamConstants.BeamRpcDuplicateShare, Record("third","cd",true));
    }

    [Fact]
    public void ForkScheduleFillsMissingMetadataButRejectsUnresolvedOrConflictingHeights()
    {
        Assert.Equal((270910UL, 690000UL), BeamJobManager.ForkSchedule("testnet", null, 690000));
        Assert.Equal((30UL, 30UL), BeamJobManager.ForkSchedule("masternet", 30, null));
        Assert.Equal((4UL, 9UL), BeamJobManager.ForkSchedule("custom", 4, 9));
        Assert.Throws<System.IO.InvalidDataException>(() => BeamJobManager.ForkSchedule(null, null, null));
        Assert.Throws<System.IO.InvalidDataException>(() => BeamJobManager.ForkSchedule("custom", 4, null));
        Assert.Throws<System.IO.InvalidDataException>(() => BeamJobManager.ForkSchedule("custom", 9, 4));
        Assert.Throws<System.IO.InvalidDataException>(() => BeamJobManager.ForkSchedule("mainnet", null, 9));
    }
}
