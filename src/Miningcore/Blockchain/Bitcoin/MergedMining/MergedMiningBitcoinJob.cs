using System.Globalization;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Crypto;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using NBitcoin;
using NBitcoin.DataEncoders;

namespace Miningcore.Blockchain.Bitcoin.MergedMining;

public class MergedMiningShareResult
{
    internal bool PooledAdmissionFailed { get; set; }
    internal Share ParentReservation { get; set; }
    internal Share AuxiliaryReservation { get; set; }
    public Share Share { get; init; }
    public string ParentBlockHex { get; init; }
    public string ParentHeaderHex { get; init; }
    public string AuxPowHex { get; init; }
    public AuxBlockTemplate AuxiliaryBlockTemplate { get; init; }
    public double AuxiliaryDifficulty { get; init; }
}

public class MergedMiningBitcoinJob : BitcoinJob
{
    private uint256 auxiliaryTargetValue;
    private BitcoinTemplate.BitcoinNetworkParams mergedNetworkParams;

    public AuxBlockTemplate AuxiliaryBlockTemplate { get; protected set; }
    public double AuxiliaryDifficulty { get; private set; }

    internal override bool RequiresCleanJobsAfter(BitcoinJob previous) =>
        base.RequiresCleanJobsAfter(previous) || previous is not MergedMiningBitcoinJob merged ||
        MergedMiningBitcoinJobManager.ClassifyAuxiliaryTemplateChange(merged.AuxiliaryBlockTemplate,
            AuxiliaryBlockTemplate) != AuxiliaryTemplateChange.None;

    public void InitMerged(BlockTemplate blockTemplate, AuxBlockTemplate auxiliaryBlockTemplate, string jobId,
        PoolConfig pc, BitcoinPoolConfigExtra extraPoolConfig, ClusterConfig cc, IMasterClock clock,
        IDestination poolAddressDestination, Network network, bool isPoS, double shareMultiplier,
        IHashAlgorithm coinbaseHasher, IHashAlgorithm headerHasher, IHashAlgorithm blockHasher)
    {
        ArgumentNullException.ThrowIfNull(auxiliaryBlockTemplate);

        AuxiliaryBlockTemplate = auxiliaryBlockTemplate;

        var auxiliaryTarget = new Target(auxiliaryBlockTemplate.Bits.HexToByteArray());
        auxiliaryTargetValue = auxiliaryTarget.ToUInt256();
        AuxiliaryDifficulty = auxiliaryTarget.Difficulty;

        var parentCoin = pc.Template.As<BitcoinTemplate>();
        mergedNetworkParams = parentCoin.GetNetwork(network.ChainName);

        base.Init(blockTemplate, jobId, pc, extraPoolConfig, cc, clock, poolAddressDestination, network,
            isPoS, shareMultiplier, coinbaseHasher, headerHasher, blockHasher);
    }

    protected override Script GenerateScriptSigInitial()
    {
        var initial = base.GenerateScriptSigInitial().ToBytes();
        var commitment = AuxPowBuilder.BuildCoinbaseCommitment(AuxiliaryBlockTemplate.Hash);
        var result = initial.Concat(commitment).ToArray();

        var totalScriptLength = result.Length + extraNoncePlaceHolderLength + scriptSigFinalBytes.Length;
        if(totalScriptLength > 100)
            throw new InvalidOperationException($"Merged-mining coinbase script is {totalScriptLength} bytes; maximum is 100 bytes");

        return new Script(result);
    }

    public MergedMiningShareResult ProcessShareMerged(StratumConnection worker, string extraNonce2,
        string nTime, string nonce, string versionBits = null)
    {
        ArgumentNullException.ThrowIfNull(worker);

        if(string.IsNullOrEmpty(extraNonce2))
            throw new StratumException(StratumError.Other, "missing extranonce2");
        if(string.IsNullOrEmpty(nTime))
            throw new StratumException(StratumError.Other, "missing ntime");
        if(string.IsNullOrEmpty(nonce))
            throw new StratumException(StratumError.Other, "missing nonce");

        var context = worker.ContextAs<MergedMiningBitcoinWorkerContext>();

        ProofHex.Require(extraNonce2, extraNoncePlaceHolderLength * 2 - context.ExtraNonce1.Length, "extraNonce2");
        ProofHex.Require(nTime, 8, "ntime");
        ProofHex.Require(nonce, 8, "nonce");
        if(nTime.Length != 8)
            throw new StratumException(StratumError.Other, "incorrect size of ntime");

        var nTimeInt = uint.Parse(nTime, NumberStyles.HexNumber);
        if(nTimeInt < BlockTemplate.CurTime || nTimeInt > ((DateTimeOffset) clock.Now).ToUnixTimeSeconds() + 7200)
            throw new StratumException(StratumError.Other, "ntime out of range");

        if(nonce.Length != 8)
            throw new StratumException(StratumError.Other, "incorrect size of nonce");

        var nonceInt = uint.Parse(nonce, NumberStyles.HexNumber);
        var versionBitsInt = ParseVersionBits(context.VersionRollingMask, versionBits);

        if(IsDuplicateSubmit(context.ExtraNonce1, extraNonce2, nTime, nonce, versionBitsInt))
            throw new StratumException(StratumError.DuplicateShare, "duplicate share");
        var result = ProcessShareMergedInternal(worker, extraNonce2, nTimeInt, nonceInt, versionBitsInt);
        if(!RegisterSubmit(context.ExtraNonce1, extraNonce2, nTime, nonce,
               versionBitsInt))
            throw new StratumException(StratumError.DuplicateShare, "duplicate share");

        return result;
    }

    private MergedMiningShareResult ProcessShareMergedInternal(StratumConnection worker, string extraNonce2,
        uint nTime, uint nonce, uint? versionBits)
    {
        var context = worker.ContextAs<MergedMiningBitcoinWorkerContext>();
        var coinbase = SerializeCoinbase(context.ExtraNonce1, extraNonce2);

        Span<byte> coinbaseHash = stackalloc byte[32];
        coinbaseHasher.Digest(coinbase, coinbaseHash);

        var headerBytes = SerializeHeader(coinbaseHash, nTime, nonce, context.VersionRollingMask, versionBits);
        Span<byte> headerHash = stackalloc byte[32];
        headerHasher.Digest(headerBytes, headerHash, (ulong) nTime, BlockTemplate, coin, mergedNetworkParams);

        var headerValue = new uint256(headerHash);
        var shareDiff = (double) new BigRational(BitcoinConstants.Diff1, headerHash.ToBigInteger()) * shareMultiplier;

        var isParentBlockCandidate = headerValue <= blockTargetValue;
        var isAuxiliaryBlockCandidate = headerValue <= auxiliaryTargetValue;

        var stratumDifficulty = context.ValidateShareDifficulty(shareDiff, isParentBlockCandidate || isAuxiliaryBlockCandidate, this);
        if(isParentBlockCandidate || isAuxiliaryBlockCandidate)
        {
            var candidateDifficulty = Math.Min(isParentBlockCandidate ? Difficulty : double.PositiveInfinity,
                isAuxiliaryBlockCandidate ? AuxiliaryDifficulty : double.PositiveInfinity);
            stratumDifficulty = BitcoinShareCredit.ForCandidate(stratumDifficulty, candidateDifficulty * shareMultiplier);
        }

        var share = new Share
        {
            BlockHeight = BlockTemplate.Height,
            NetworkDifficulty = Difficulty,
            Difficulty = stratumDifficulty / shareMultiplier,
            ShareDifficulty = shareDiff,
            ActualDifficulty = shareDiff / shareMultiplier,
            IsBlockCandidate = isParentBlockCandidate,
        };

        string parentBlockHex = null;

        if(isParentBlockCandidate)
        {
            Span<byte> blockHash = stackalloc byte[32];
            blockHasher.Digest(headerBytes, blockHash, nTime);
            share.BlockHash = blockHash.ToHexString();
            parentBlockHex = SerializeBlock(headerBytes, coinbase).ToHexString();
        }

        var auxPowHex = isAuxiliaryBlockCandidate
            ? AuxPowBuilder.BuildAuxPow(coinbase, mt.Steps.ToArray(), headerBytes).ToHexString()
            : null;

        return new MergedMiningShareResult
        {
            Share = share,
            ParentBlockHex = parentBlockHex,
            ParentHeaderHex = headerBytes.ToHexString(),
            AuxPowHex = auxPowHex,
            AuxiliaryBlockTemplate = AuxiliaryBlockTemplate,
            AuxiliaryDifficulty = AuxiliaryDifficulty,
        };
    }
}
