using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Crypto;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Native;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using NBitcoin;
using NBitcoin.DataEncoders;
using NBitcoin.Zcash;

namespace Miningcore.Blockchain.Beam;

public class BeamJob : Miningcore.Mining.ICandidateCreditJob
{
    double Miningcore.Mining.ICandidateCreditJob.CandidateDifficulty => Difficulty;

    internal BeamJob ForWorker(Miningcore.Mining.WorkerContextBase context, string prefix = null, Func<string> nextId = null) =>
        context.JobForDifficulty(this, (_, id) =>
        {
            var result = (BeamJob) MemberwiseClone();
            result.JobId = id;
            result.issuedPrefix = prefix;
            return result;
        }, JobId, nextId, workerCopy: true);

    protected IMasterClock clock;
    protected BeamCoinTemplate coin;
    
    internal BeamProofHistory ProofHistory { get; init; } = new();
    private BeamProofHistory.Round proofRound;
    private BeamProofHistory.Puzzle proofInput;
    private string issuedPrefix;

    protected BeamHash solver;
    internal BeamDaemonSession DaemonSession { get; init; }
    // Shared by all worker clones and all templates issued at this height before retirement.
    internal sealed class Eligibility
    {
        private long until = long.MaxValue;
        internal void Retire() => Interlocked.CompareExchange(ref until, TimeProvider.System.GetTimestamp(), long.MaxValue);
        internal bool Admits(Miningcore.Mining.ShareReceipt? receipt)
        {
            var cutoff = Volatile.Read(ref until);
            return cutoff == long.MaxValue || receipt is {} stamp && ReferenceEquals(stamp.Clock, TimeProvider.System) && stamp.Timestamp < cutoff;
        }
    }
    internal Eligibility Admission { get; init; }
    protected readonly IHashAlgorithm sha256S = new Sha256S();

    private (Share Share, string BlockHex, short stratumError) ProcessShareInternal(StratumConnection worker, string nonce,
        string solution)
    {
        var context = worker.ContextAs<BeamWorkerContext>();
        
        var headerBytes = (Span<byte>) BlockTemplate.Input.HexToByteArray();
        var solutionBytes = (Span<byte>) solution.HexToByteArray();
        var nonceBytes = (Span<byte>) nonce.HexToByteArray();

        // verify solution
        if(!solver.Verify(headerBytes, solutionBytes, nonceBytes, BlockTemplate.PowType))
            return (new Share {}, null, BeamConstants.BeamRpcInvalidShare);
        
        // hash block-solution
        Span<byte> solutionHash = stackalloc byte[32];
        sha256S.Digest(solutionBytes, solutionHash);
        BigInteger solutionHashValue = new BigInteger(solutionHash, true, true);
        
        // calc share-diff
        var shareDiff = (double) new BigRational(BeamConstants.BigMaxValue, solutionHashValue);
        
        //throw new StratumException(StratumError.Other, $"Job difficulty: {BlockTemplate.Difficulty}, Job packed difficulty: {BlockTemplate.PackedDifficulty}, stratum difficulty: {stratumDifficulty}, shareDiff: {shareDiff}, BigMaxValue: {BeamConstants.BigMaxValue}, solutionHashValue: {solutionHashValue}");
        
        // check if the share meets the much harder block difficulty (block candidate)
        var isBlockCandidate = shareDiff >= BlockTemplate.Difficulty;

        if(!context.TryValidateShareDifficulty(shareDiff, isBlockCandidate, this, out var stratumDifficulty))
            return (new Share { Difficulty = shareDiff }, null, BeamConstants.BeamRpcLowDifficultyShare);

        var result = new Share
        {
            BlockHeight = (long) BlockTemplate.Height,
            NetworkDifficulty = Difficulty,
            Difficulty = stratumDifficulty
        };

        if(isBlockCandidate)
        {
            result.IsBlockCandidate = true;
            //result.BlockHash = solution + nonce;
            result.BlockHash = solutionHash.ToHexString();
        }

        return (result, null, BeamConstants.BeamRpcShareAccepted);
    }

    #region API-Surface

    public void Init(BeamBlockTemplate blockTemplate, string jobId,
        PoolConfig poolConfig, ClusterConfig clusterConfig, IMasterClock clock,
        BeamHash solver)
    {
        Contract.RequiresNonNull(blockTemplate);
        Contract.RequiresNonNull(poolConfig);
        Contract.RequiresNonNull(clusterConfig);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(solver);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(jobId));

        this.clock = clock;
        coin = poolConfig.Template.As<BeamCoinTemplate>();
        BlockTemplate = blockTemplate;
        proofInput = BeamProofHistory.Input(blockTemplate.PowType, blockTemplate.Input);
        JobId = jobId;
        blockTemplate.Difficulty = BeamUtils.UnpackedDifficulty(blockTemplate.PackedDifficulty);
        Difficulty = blockTemplate.Difficulty;

        // Misc
        this.solver = solver;
        Miningcore.Mining.CandidateShareCredit.Initialize(this);
        proofRound = ProofHistory.Observe(blockTemplate.Height, proofInput);
    }

    public BeamBlockTemplate BlockTemplate { get; protected set; }
    public double Difficulty { get; protected set; }

    public string JobId { get; protected set; }

    public (Share Share, string BlockHex, short stratumError) ProcessShare(StratumConnection worker, string nonce, string solution) =>
        ProcessShare(worker, nonce, solution, false);

    internal (Share Share, string BlockHex, short stratumError) ProcessShare(StratumConnection worker, string nonce, string solution, bool candidatesOnly)
    {
        Contract.RequiresNonNull(worker);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(nonce));
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(solution));

        // validate nonce
        if(!ProofHex.IsExact(nonce, BeamConstants.NonceSize) ||
            (issuedPrefix ?? DaemonSession?.Login?.Nonceprefix) is { } prefix &&
            !nonce.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return (new Share {}, null, BeamConstants.BeamRpcShareBadNonce);

        // validate solution
        if(!ProofHex.IsExact(solution, BeamConstants.SolutionSize))
            return (new Share {}, null, BeamConstants.BeamRpcShareBadSolution);

        var key = BeamProofHistory.Key(BlockTemplate.PowType, BlockTemplate.Input, nonce, solution);
        var admission = ProofHistory.Check(proofRound, proofInput, key, false);
        if(admission != BeamConstants.BeamRpcShareAccepted)
            return (new Share {}, null, admission);
        var result = ProcessShareInternal(worker, nonce, solution);
        if(candidatesOnly)
        {
            if(result.stratumError == BeamConstants.BeamRpcInvalidShare) return result;
            if(!result.Share.IsBlockCandidate) return (new Share {}, null, BeamConstants.BeamRpcExpired);
            return result; // Reserve in the serialized sender slot before journalling the intent.
        }
        if(result.stratumError != BeamConstants.BeamRpcShareAccepted)
            return result;
        admission = ProofHistory.Check(proofRound, proofInput, key, true, result.Share.IsBlockCandidate, issuedPrefix);
        if(admission == BeamConstants.BeamRpcShareAccepted)
            result.Share.ReleaseUnadmittedBeamProof = ReleaseOnce(key);
        return admission == BeamConstants.BeamRpcShareAccepted ? result :
            (admission == BeamConstants.BeamRpcCapacityRejected ? result.Share : new Share {}, null, admission);
    }

    internal Action ReleaseUnadmitted(string nonce, string solution) =>
        ReleaseOnce(BeamProofHistory.Key(BlockTemplate.PowType, BlockTemplate.Input, nonce, solution));

    private Action ReleaseOnce(string key)
    {
        int released = 0;
        return () =>
        {
            if(Interlocked.Exchange(ref released,1)==0) ProofHistory.ReleaseUnadmitted(proofRound,proofInput,key,issuedPrefix);
        };
    }

    internal short AdmitLateWrite(string nonce, string solution) => ProofHistory.Check(proofRound, proofInput,
        BeamProofHistory.Key(BlockTemplate.PowType, BlockTemplate.Input, nonce, solution), true, true, issuedPrefix);
    
    public object[] GetJobParamsForStratum()
    {
        return new object[]
        {
            JobId,
            BlockTemplate.Height,
            BlockTemplate.Difficulty,
            BlockTemplate.PackedDifficulty,
            BlockTemplate.Input,
            BlockTemplate.PowType,
            true
        };
    }

    #endregion // API-Surface
}
