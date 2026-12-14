using System.Collections.Concurrent;
using System.Globalization;
using Miningcore.Blockchain.Zano.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Native;
using Miningcore.Stratum;
using Miningcore.Util;
using Org.BouncyCastle.Math;
using Miningcore.Crypto.Hashing.Progpow;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Blockchain.Zano;

public class ZanoJob : Miningcore.Mining.ICandidateCreditJob
{
    double Miningcore.Mining.ICandidateCreditJob.CandidateDifficulty => BlockTemplate.Difficulty;

    public ZanoJob(GetBlockTemplateResponse blockTemplate, byte[] instanceId,
        ZanoCoinTemplate coin, PoolConfig poolConfig, ClusterConfig clusterConfig, string prevHash, IProgpowCache progpowHasher)
    {
        Contract.RequiresNonNull(blockTemplate);
        Contract.RequiresNonNull(poolConfig);
        Contract.RequiresNonNull(clusterConfig);
        Contract.RequiresNonNull(instanceId);
        Contract.RequiresNonNull(progpowHasher);

        BlockTemplate = blockTemplate;
        PrepareBlobTemplate(instanceId);
        PrevHash = prevHash;
        ReservedOffset = BlockTemplate?.ReservedOffset ?? ZanoConstants.BlockTemplateReservedOffset;
        this.progpowHasher = progpowHasher;

        Span<byte> heightBytes = stackalloc byte[8];
        // inject height (big-endian) at the end of the reserved area
        var bytes = BitConverter.GetBytes(BlockTemplate.Height.ToBigEndian());
        bytes.CopyTo(heightBytes[4..]);

        Height = heightBytes.ToHexString(true);
        if(coin.ShareMultiplier != 1d)
            throw new ArgumentOutOfRangeException(nameof(shareMultiplier), "Zano requires shareMultiplier=1");
        shareMultiplier = coin.ShareMultiplier;

        blobType = coin.BlobType;
        Miningcore.Mining.CandidateShareCredit.Initialize(this);
    }

    protected double shareMultiplier;
    protected IProgpowCache progpowHasher;

    private int ReservedOffset;
    private byte[] blobTemplate;
    private byte[] instanceId;
    private long extraNonce;

    // The native mining header does not include our bookkeeping extranonce.
    // One header/nonce proof has exactly one owner across polls and connections.
    internal readonly ConcurrentDictionary<ulong, byte> AcceptedNonces = new();
    private readonly int blobType;

    protected virtual void PrepareBlobTemplate(byte[] instanceId)
    {
        this.instanceId = instanceId;
        blobTemplate = BlockTemplate.Blob.HexToByteArray();
    }

    private byte[] miningHeader;

    internal static void ValidateMetadata(GetBlockTemplateResponse template)
    {
        if(template?.Status != "OK" || template.Difficulty <= 0 || template.Height is 0 or > int.MaxValue ||
            !ProofHex.IsExact(template.PreviousBlockhash, 64) || !ProofHex.IsExact(template.SeedHash, 64) ||
            !ProofHex.IsHex(template.Blob) || template.Blob.Length % 2 != 0)
            throw new InvalidDataException("Invalid Zano template metadata");
    }

    internal void ValidateWorkDomain(ReadOnlySpan<byte> domain)
    {
        ValidateMetadata(BlockTemplate);
        if(!string.Equals(PrevHash, BlockTemplate.PreviousBlockhash, StringComparison.OrdinalIgnoreCase) ||
            !Convert.FromHexString(BlockTemplate.SeedHash).AsSpan().SequenceEqual(progpowHasher.SeedHash) ||
            !ZanonoteBindings.VerifyTemplate(blobTemplate, Convert.FromHexString(PrevHash), BlockTemplate.Height))
            throw new InvalidDataException("Inconsistent Zano template, parent, generation height or ProgPoWZ seed (#334)");

        var offset = blobTemplate.AsSpan().IndexOf(domain);
        if(domain.IsEmpty || offset < 0 || blobTemplate.AsSpan(offset + 1).IndexOf(domain) >= 0)
            throw new InvalidDataException("Zano template must contain the requested extra_text exactly once (#334)");

        // A byte string appended outside the native mining commitment would
        // give a false sense of isolation. Probe a copy, never the issued work.
        var header = EncodeBlob(0);
        var probe = (byte[]) blobTemplate.Clone();
        probe[offset + domain.Length - 1] ^= 1;
        Span<byte> changed = stackalloc byte[ZanoConstants.EncodeBlobSize];
        ZanonoteBindings.GetBlobId(probe, changed);
        if(changed.SequenceEqual(header))
            throw new InvalidDataException("Zano mining header does not commit to extra_text (#334)");
    }

    protected virtual byte[] EncodeBlob(uint workerExtraNonce)
    {
        // The daemon commitment is immutable. Do not expose the cached bytes
        // to the native verifier (or a caller) for modification.
        var header = LazyInitializer.EnsureInitialized(ref miningHeader, () =>
        {
            var bytes = new byte[ZanoConstants.EncodeBlobSize];
            ZanonoteBindings.GetBlobId(blobTemplate, bytes);
            return bytes;
        });
        return (byte[]) header.Clone();
    }

    protected virtual string EncodeTarget(double difficulty, int size = 32)
    {
        if(size == 4) Cryptonote.CryptonoteDifficulty.ValidateShortAssignment(difficulty);
        else Cryptonote.CryptonoteDifficulty.Validate(difficulty, Cryptonote.CryptonoteDifficulty.FullTargetMaximum);
        var diff = BigInteger.ValueOf(checked((long) (difficulty * 255d)));
        var quotient = ZanoConstants.Diff1.Divide(diff).Multiply(BigInteger.ValueOf(255));
        var bytes = quotient.ToByteArray().AsSpan();
        Span<byte> padded = stackalloc byte[ZanoConstants.TargetPaddingLength];
        padded.Clear();

        var padLength = padded.Length - bytes.Length;

        if(padLength > 0)
            bytes.CopyTo(padded.Slice(padLength, bytes.Length));
        else
            bytes.Slice(bytes.Length - padded.Length, padded.Length).CopyTo(padded);

        if(padded[..size].IndexOfAnyExcept((byte) 0) < 0)
            throw new ArgumentOutOfRangeException(nameof(difficulty), "Difficulty produces a zero target");

        if(size == 4 && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(padded[..4]) < Cryptonote.CryptonoteDifficulty.ShortTargetMinimum)
            throw new ArgumentOutOfRangeException(nameof(difficulty), "Difficulty exceeds the short-target precision limit");

        padded = padded[..size];

        return padded.ToHexString(true);
    }

    protected virtual byte[] SerializeSubmittedBlock(ulong nonce) =>
        ZanonoteBindings.ConvertBlock(blobTemplate, blobTemplate.Length, nonce);

    protected virtual void ComputeBlockId(byte[] block, byte[] hash) => ZanonoteBindings.GetBlockId(block, hash);

    #region API-Surface

    public string PrevHash { get; }
    public GetBlockTemplateResponse BlockTemplate { get; }
    public string Height { get; protected set; }

    public virtual ZanoWorkerJob PrepareWorkerJob(double difficulty)
    {
        Cryptonote.CryptonoteDifficulty.Validate(difficulty, Cryptonote.CryptonoteDifficulty.FullTargetMaximum);
        var workerExtraNonce = checked((uint) Interlocked.Increment(ref extraNonce));

        var workerJob = new ZanoWorkerJob(EncodeBlob(workerExtraNonce).ToHexString(true), difficulty);
        workerJob.DifficultyTemplate = this;
        workerJob.Height = Height;
        workerJob.ExtraNonce = workerExtraNonce;
        workerJob.SeedHash = BlockTemplate.SeedHash.HexToByteArray().ToHexString(true);
        workerJob.Target = EncodeTarget(workerJob.Difficulty);

        return workerJob;
    }

    // Zano check_hash: the full unsigned 256-bit product must not overflow.
    // Avoid rounding an adjacent non-winning hash onto the network target.
    internal static bool MeetsNetworkTarget(System.Numerics.BigInteger hash, long difficulty) =>
        difficulty > 0 && hash.Sign >= 0 && hash * difficulty <= ZanoConstants.Diff1b;

    public virtual (Share Share, string BlobHex) ProcessShare(ILogger logger, string nonce, uint workerExtraNonce, StratumConnection worker)
    {
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(nonce));
        Contract.Requires<ArgumentException>(workerExtraNonce != 0);

        var context = worker.ContextAs<ZanoWorkerContext>();

        // validate nonce
        if(!ProofHex.IsExact(nonce, 16) || !ZanoConstants.RegexValidNonce.IsMatch(nonce))
            throw new StratumException(StratumError.MinusOne, "malformed nonce");

        if(!ulong.TryParse(nonce, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var fullNonce))
            throw new StratumException(StratumError.MinusOne, "bad nonce " + nonce);

        // compute
        if(!progpowHasher.Compute(logger, (int) BlockTemplate.Height, EncodeBlob(workerExtraNonce), fullNonce, out var _, out var resultBytes))
            throw new StratumException(StratumError.MinusOne, "bad hash");

        resultBytes.ReverseInPlace();

        // check difficulty
        var headerValue = resultBytes.AsSpan().ToBigInteger();
        var isBlockCandidate = MeetsNetworkTarget(headerValue, BlockTemplate.Difficulty);
        var shareDiff = headerValue.IsZero ? double.MaxValue :
            (double) new BigRational(ZanoConstants.Diff1b, headerValue) * shareMultiplier;

        var stratumDifficulty = context.ValidateHeaderDifficulty(this, workerExtraNonce, shareDiff, isBlockCandidate);

        var result = new Share
        {
            BlockHeight = BlockTemplate.Height,
            Difficulty = Cryptonote.CryptonoteDifficulty.NormalizeShareCredit(stratumDifficulty, shareMultiplier),
        };

        if(isBlockCandidate)
        {
            var blobBytes = SerializeSubmittedBlock(fullNonce);
            if(blobBytes == null || blobBytes.Length == 0)
                throw new InvalidDataException("Native Zano block serialization failed");
            byte[] blockHash = new byte[32];
            // compute blob hash
            ComputeBlockId(blobBytes, blockHash);

            // Fill in block-relevant fields
            result.IsBlockCandidate = true;
            result.BlockHash = blockHash.ToHexString();

            return (result, blobBytes.ToHexString());
        }

        return (result, null);
    }

    #endregion // API-Surface
}
