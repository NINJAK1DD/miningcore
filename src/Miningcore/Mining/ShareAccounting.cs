using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Persistence.Model;
using Share = Miningcore.Blockchain.Share;
using Newtonsoft.Json;

namespace Miningcore.Mining;

internal static class ShareAccounting
{
    internal static bool UsesPps(PoolConfig pool) =>
        pool?.PaymentProcessing?.Enabled == true &&
        pool.PaymentProcessing.PayoutScheme == PayoutScheme.PPS;

    // Preserve issued liabilities across configuration changes; a scheme name
    // alone must never make an ordinary statistical share a financial envelope.
    internal static bool HasPpsLiability(Share share) => share != null &&
        (share.PpsCalculatedAmount.HasValue || share.PairedShare?.PpsCalculatedAmount.HasValue == true);

    internal static readonly TimeSpan EvidencePruneSafetyMargin =
        TimeSpan.FromDays(1);
    // NUMERIC(38,24) reserves 24 fractional digits and therefore permits fewer
    // than 10^14 whole coins. Reject unsupported liabilities before admission.
    internal const decimal PpsCalculatedAmountExclusiveUpperBound =
        100_000_000_000_000m;

    internal static string CreateId() => Guid.NewGuid().ToString("N");

    internal static Guid ParseCanonicalId(string value)
    {
        if(value?.Length != 32 || value.Any(x =>
               !(x is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
           !Guid.TryParseExact(value, "N", out var result) || result == Guid.Empty)
            throw new InvalidDataException(
                "Share accounting id must be a lowercase, non-zero UUID without separators");

        return result;
    }

    internal static Share[] ValidateAndFlatten(Share envelope,
        IReadOnlyDictionary<string, PoolConfig> pools,bool allowHistoricalAuxiliary=false)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(pools);

        if(envelope.PairedShare?.WinningAccountingId != null || (envelope.WinningAccountingId.HasValue &&
            (!envelope.BlockOnly || !envelope.IsBlockCandidate || envelope.WinningAccountingId == Guid.Empty ||
             envelope.BlockType is not ("auxpow" or "auxpow-claim" or "merged-parent" or "merged-parent-uncertain"))))
            throw new InvalidDataException("A winning accounting reference is valid only on merged block candidates");

        if(envelope.BlockOnly)
        {
            if(envelope.PairedShare != null || !string.IsNullOrEmpty(envelope.AccountingId) ||
               envelope.AccountingRole != ShareAccountingRole.None ||
               envelope.RewardBasisSatoshis != 0 ||
               envelope.PpsCalculatedAmount.HasValue || envelope.PpsArithmeticVersion != 0)
                throw new InvalidDataException(
                    "Block-only records must not carry ordinary share-accounting data");

            ValidateDirectSettlementEvidence(envelope);

            return Array.Empty<Share>();
        }

        if(HasDirectSettlementEvidence(envelope))
            throw new InvalidDataException(
                "Ordinary shares must not carry direct coinbase settlement evidence");

        if(string.IsNullOrEmpty(envelope.AccountingId))
        {
            if(envelope.PairedShare != null ||
               envelope.AccountingRole != ShareAccountingRole.None ||
               envelope.RewardBasisSatoshis != 0 ||
               envelope.PpsCalculatedAmount.HasValue || envelope.PpsArithmeticVersion != 0)
                throw new InvalidDataException(
                    "Unidentified shares must not carry partial accounting data");

            return new[] { envelope };
        }

        ParseCanonicalId(envelope.AccountingId);
        ValidateProjection(envelope, pools);

        if(envelope.PairedShare == null)
        {
            if(envelope.AccountingRole != ShareAccountingRole.Single)
                throw new InvalidDataException(
                    "An unpaired accounting share must have the single-chain role");

            return new[] { envelope };
        }

        var auxiliary = envelope.PairedShare;
        if(envelope.AccountingRole != ShareAccountingRole.Parent ||
           auxiliary.AccountingRole != ShareAccountingRole.Auxiliary ||
           auxiliary.PairedShare != null)
            throw new InvalidDataException(
                "A paired accounting envelope must contain exactly one parent and one auxiliary projection");
        if(!string.Equals(envelope.AccountingId, auxiliary.AccountingId,
               StringComparison.Ordinal))
            throw new InvalidDataException(
                "Paired share projections have different accounting ids");
        if(string.Equals(envelope.PoolId, auxiliary.PoolId,
               StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Paired share projections must target different pools");

        ValidateProjection(auxiliary, pools, allowHistoricalAuxiliary);
        RequireSame(!string.Equals(envelope.Worker, auxiliary.Worker,
            StringComparison.Ordinal), "worker");
        RequireSame(!string.Equals(envelope.UserAgent, auxiliary.UserAgent,
            StringComparison.Ordinal), "user agent");
        RequireSame(!string.Equals(envelope.IpAddress, auxiliary.IpAddress,
            StringComparison.Ordinal), "source IP");
        RequireSame(!string.Equals(envelope.Source, auxiliary.Source,
            StringComparison.Ordinal), "cluster source");
        RequireSame(!string.Equals(envelope.SessionId, auxiliary.SessionId,
            StringComparison.Ordinal), "session id");
        RequireSame(envelope.Created != auxiliary.Created, "timestamp");
        RequireSame(envelope.ShareDifficulty != auxiliary.ShareDifficulty,
            "achieved miner difficulty");

        return new[] { envelope, auxiliary };
    }

    private static bool HasDirectSettlementEvidence(Share share) =>
        !string.IsNullOrEmpty(share.SettlementMode) ||
        share.GrossRewardSatoshis.HasValue ||
        share.DirectMinerRewardSatoshis.HasValue ||
        !string.IsNullOrEmpty(share.DirectMinerScriptPubKey) ||
        !string.IsNullOrEmpty(share.DirectRecipientOutputs) ||
        !string.IsNullOrEmpty(share.DirectSubmissionState) ||
        !string.IsNullOrEmpty(share.DirectSubmissionBlock) ||
        share.DirectSubmissionAttempts.HasValue ||
        share.DirectSubmissionDefinitiveMisses.HasValue ||
        share.DirectSubmissionLastAttempt.HasValue;

    private static void ValidateDirectSettlementEvidence(Share share)
    {
        var hasEvidence = HasDirectSettlementEvidence(share);
        if(!hasEvidence)
            return;

        if(!string.Equals(share.BlockType,
               BitcoinDirectCoinbaseSettlement.BlockType,
               StringComparison.Ordinal) ||
           !string.Equals(share.SettlementMode,
               BitcoinDirectCoinbaseSettlement.Mode,
               StringComparison.Ordinal) ||
           share.GrossRewardSatoshis is not > 0 ||
           share.DirectMinerRewardSatoshis is not > 0 ||
           share.DirectMinerRewardSatoshis > share.GrossRewardSatoshis ||
           string.IsNullOrWhiteSpace(share.DirectMinerScriptPubKey) ||
           string.IsNullOrWhiteSpace(share.DirectRecipientOutputs))
            throw new InvalidDataException(
                "Direct coinbase block records require complete immutable settlement evidence");

        if(share.DirectMinerScriptPubKey.Length % 2 != 0 ||
           share.DirectMinerScriptPubKey.Any(x =>
               !(x is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException(
                "Direct coinbase miner script must be canonical lowercase hexadecimal");

        BitcoinDirectCoinbaseOutput[] outputs;
        try
        {
            outputs = JsonConvert.DeserializeObject<
                BitcoinDirectCoinbaseOutput[]>(
                share.DirectRecipientOutputs) ??
                Array.Empty<BitcoinDirectCoinbaseOutput>();
        }
        catch(JsonException ex)
        {
            throw new InvalidDataException(
                "Direct coinbase recipient evidence must be valid JSON", ex);
        }

        var scripts = new HashSet<string>(StringComparer.Ordinal)
        {
            share.DirectMinerScriptPubKey,
        };
        long total = share.DirectMinerRewardSatoshis.Value;
        foreach(var output in outputs)
        {
            if(output == null || string.IsNullOrWhiteSpace(output.Address) ||
               string.IsNullOrWhiteSpace(output.ScriptPubKey) ||
               output.ScriptPubKey.Length % 2 != 0 ||
               output.ScriptPubKey.Any(x =>
                   !(x is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
               output.AmountSatoshis <
                   BitcoinDirectCoinbase.MinimumOutputSatoshis ||
               !scripts.Add(output.ScriptPubKey))
                throw new InvalidDataException(
                    "Direct coinbase recipient evidence contains an invalid or duplicate output");
            total = checked(total + output.AmountSatoshis);
        }

        if(total != share.GrossRewardSatoshis.Value)
            throw new InvalidDataException(
                "Direct coinbase settlement outputs do not sum to the gross reward");

        BitcoinDirectSubmission.ValidatePreparedShare(share);
    }

    internal static void ValidateReplayHorizon(Share envelope, DateTime nowUtc,
        int retentionDays)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if(string.IsNullOrEmpty(envelope.AccountingId))
            return;
        if(retentionDays <= 0)
            throw new ArgumentOutOfRangeException(nameof(retentionDays));

        nowUtc = nowUtc.Kind == DateTimeKind.Utc
            ? nowUtc
            : nowUtc.ToUniversalTime();
        var oldest = nowUtc.AddDays(-retentionDays);
        var newest = nowUtc.AddMinutes(5);
        if(envelope.Created < oldest)
            throw new InvalidDataException(
                $"Share accounting evidence is older than the configured {retentionDays}-day replay horizon; preserve it for manual financial reconciliation");
        if(envelope.Created > newest)
            throw new InvalidDataException(
                "Share accounting evidence is more than five minutes in the future");
    }

    private static void RequireSame(bool mismatch, string field)
    {
        if(mismatch)
            throw new InvalidDataException(
                $"Paired share projections have different {field} values");
    }

    private static void ValidateProjection(Share share,
        IReadOnlyDictionary<string, PoolConfig> pools,bool allowHistorical=false)
    {
        if(string.IsNullOrWhiteSpace(share.PoolId) ||
           (!allowHistorical && !pools.ContainsKey(share.PoolId)))
            throw new InvalidDataException(
                $"Accounting share targets unknown pool '{share.PoolId}'");
        if(share.BlockHeight < 0)
            throw new InvalidDataException("Accounting block height must be non-negative");
        if(string.IsNullOrWhiteSpace(share.Miner) ||
           string.IsNullOrWhiteSpace(share.SessionId) ||
           string.IsNullOrWhiteSpace(share.IpAddress) ||
           share.Created.Kind != DateTimeKind.Utc ||
           !double.IsFinite(share.Difficulty) || share.Difficulty <= 0 ||
           !double.IsFinite(share.ShareDifficulty) || share.ShareDifficulty <= 0 ||
           !double.IsFinite(share.ActualDifficulty) || share.ActualDifficulty <= 0 ||
           !double.IsFinite(share.NetworkDifficulty) || share.NetworkDifficulty <= 0 ||
           share.RewardBasisSatoshis <= 0 ||
           share.PpsCalculatedAmount is <= 0 ||
           share.PpsArithmeticVersion is not (0 or 1) ||
           (share.PpsArithmeticVersion != 0 && !share.PpsCalculatedAmount.HasValue))
            throw new InvalidDataException(
                $"Accounting share for pool '{share.PoolId}' is incomplete or non-finite");
    }

    internal static Persistence.Model.Share ToPersistenceShare(Share share)
    {
        Guid? id = string.IsNullOrEmpty(share.AccountingId)
            ? null
            : ParseCanonicalId(share.AccountingId);

        return new Persistence.Model.Share
        {
            PoolId = share.PoolId,
            BlockHeight = checked((ulong) share.BlockHeight),
            Miner = share.Miner,
            Worker = share.Worker,
            UserAgent = share.UserAgent,
            Difficulty = share.Difficulty,
            ShareDifficulty = share.ShareDifficulty,
            ActualDifficulty = share.ActualDifficulty,
            NetworkDifficulty = share.NetworkDifficulty,
            IpAddress = share.IpAddress,
            Source = share.Source,
            SessionId = share.SessionId,
            AccountingId = id,
            AccountingRole = id.HasValue ? checked((short) share.AccountingRole) : null,
            RewardBasisSatoshis = id.HasValue ? share.RewardBasisSatoshis : null,
            Created = share.Created,
        };
    }

    internal static void AttachPpsCreditEvidence(PoolConfig pool, Share share)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(share);

        if(pool.PaymentProcessing?.Enabled != true ||
           pool.PaymentProcessing.PayoutScheme != PayoutScheme.PPS)
        {
            share.PpsCalculatedAmount = null;
            share.PpsArithmeticVersion = 0;
            return;
        }

        share.PpsArithmeticVersion = ArithmeticVersionAt(pool, share.Created);
        share.PpsCalculatedAmount = CalculatePpsAmount(pool, share);
    }

    internal static PpsShareCredit CreatePpsCredit(PoolConfig pool, Share share,
        bool allowMissingPpsConfiguration = false)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(share);

        if(share.PpsArithmeticVersion is not (0 or 1) ||
           (!share.PpsCalculatedAmount.HasValue && share.PpsArithmeticVersion != 0))
            throw new InvalidDataException("Unknown or incomplete PPS arithmetic evidence");

        var hasPaymentConfiguration = pool.PaymentProcessing != null;
        var configuredPps = pool.PaymentProcessing?.PayoutScheme ==
            PayoutScheme.PPS;

        if(!share.PpsCalculatedAmount.HasValue)
        {
            if(configuredPps)
                throw new InvalidDataException(
                    $"PPS share for pool '{pool.Id}' is missing immutable liability evidence");

            return null;
        }

        if(hasPaymentConfiguration && !configuredPps)
            throw new InvalidDataException(
                $"Non-PPS pool '{pool.Id}' received unexpected PPS liability evidence");
        if(!hasPaymentConfiguration && !allowMissingPpsConfiguration)
            throw new InvalidDataException(
                $"Pool '{pool.Id}' received PPS liability evidence without an explicit PPS payout contract");
        var sanitizedRecovery = allowMissingPpsConfiguration && !hasPaymentConfiguration;
        ValidatePpsTemplateContract(pool, sanitizedRecovery);

        var calculated = share.PpsCalculatedAmount.Value;
        ValidatePpsCalculatedAmount(pool.Id, calculated, true);
        if(hasPaymentConfiguration)
        {
            if(share.PpsArithmeticVersion != ArithmeticVersionAt(pool, share.Created) ||
               calculated != CalculatePpsAmount(pool, share))
                throw new InvalidDataException(
                    $"PPS liability evidence for pool '{pool.Id}' conflicts with its accepting configuration");
        }
        else if(!RecoveryMaximumCoversCalculated(pool, share, calculated,
            sanitizedRecovery))
            throw new InvalidDataException(
                $"Recovery PPS liability evidence for pool '{pool.Id}' exceeds the maximum independently derived from its immutable share inputs");

        return new PpsShareCredit
        {
            PoolId = pool.Id,
            AccountingId = ParseCanonicalId(share.AccountingId),
            Address = share.Miner,
            CalculatedAmount = calculated,
            ArithmeticVersion = share.PpsArithmeticVersion,
            Difficulty = share.Difficulty,
            NetworkDifficulty = share.NetworkDifficulty,
            RewardBasisSatoshis = share.RewardBasisSatoshis,
            Created = share.Created,
        };
    }

    internal static short ArithmeticVersionAt(PoolConfig pool, DateTime created)
    {
        var activation = pool.PaymentProcessing?.PpsBinary64Activation;
        if(activation.HasValue && (activation.Value.Kind != DateTimeKind.Utc || activation.Value.Ticks % 10 != 0 || created.Kind != DateTimeKind.Utc))
            throw new InvalidDataException("PPS arithmetic cutover must be microsecond-aligned UTC and share timestamps must be UTC");
        return activation.HasValue && created >= activation.Value ? PpsArithmetic.CoreDrpBinary64V1 : PpsArithmetic.LegacyDecimal;
    }

    private static decimal CalculatePpsAmount(PoolConfig pool, Share share)
    {
        ValidatePpsTemplateContract(pool, false);

        var recipients = pool.RewardRecipients ?? Array.Empty<RewardRecipient>();
        if(recipients.Any(x => x == null || x.Percentage < 0))
            throw new InvalidDataException(
                $"Pool '{pool.Id}' contains a null or negative reward-recipient percentage");

        decimal recipientPercent;
        try
        {
            recipientPercent = recipients.Where(x => x.Percentage > 0)
                .Sum(x => x.Percentage);
        }
        catch(OverflowException ex)
        {
            throw new InvalidDataException(
                $"Pool '{pool.Id}' reward-recipient percentages exceed the supported accounting range",
                ex);
        }

        if(recipientPercent >= 100)
            throw new InvalidDataException(
                $"Pool '{pool.Id}' must retain a positive reward fraction for PPS");

        if(share.PpsArithmeticVersion == PpsArithmetic.CoreDrpBinary64V1)
            return PpsArithmetic.Calculate(share.RewardBasisSatoshis, share.Difficulty,
                share.NetworkDifficulty, 100m - recipientPercent);
        if(share.PpsArithmeticVersion != PpsArithmetic.LegacyDecimal)
            throw new InvalidDataException("Unsupported PPS arithmetic version");

        decimal retainedReward;
        decimal calculated;

        try
        {
            var reward = share.RewardBasisSatoshis / 100_000_000m;
            retainedReward = reward * (1m - recipientPercent / 100m);
            var difficulty = (decimal) share.Difficulty;
            var networkDifficulty = (decimal) share.NetworkDifficulty;
            if(networkDifficulty <= 0)
                throw new InvalidDataException("Legacy PPS network difficulty must be positive at decimal precision");
            calculated = retainedReward * difficulty / networkDifficulty;
        }
        catch(OverflowException ex)
        {
            throw new InvalidDataException(
                $"PPS liability for pool '{pool.Id}' exceeds the supported decimal accounting range", ex);
        }

        calculated = decimal.Round(calculated, 24, MidpointRounding.ToZero);
        ValidatePpsCalculatedAmount(pool.Id, calculated, true);
        return calculated;
    }

    private static bool RecoveryMaximumCoversCalculated(PoolConfig pool,
        Share share, decimal calculated, bool allowUnavailableTemplate)
    {
        ValidatePpsTemplateContract(pool, allowUnavailableTemplate);

        if(share.PpsArithmeticVersion == PpsArithmetic.CoreDrpBinary64V1)
            return PpsArithmetic.WithinMaximum(calculated, share.RewardBasisSatoshis,
                share.Difficulty, share.NetworkDifficulty);

        decimal difficulty;
        decimal networkDifficulty;
        try
        {
            difficulty = (decimal) share.Difficulty;
            networkDifficulty = (decimal) share.NetworkDifficulty;
        }
        catch(OverflowException ex)
        {
            throw new InvalidDataException(
                $"Recovery PPS liability inputs for pool '{pool.Id}' exceed the supported decimal accounting range",
                ex);
        }

        var reward = share.RewardBasisSatoshis / 100_000_000m;
        if(reward <= 0 || difficulty <= 0 || networkDifficulty <= 0)
            throw new InvalidDataException(
                $"Recovery PPS liability inputs for pool '{pool.Id}' must be positive");

        // Compare calculated * networkDifficulty <= reward * difficulty as exact
        // decimal rationals. This avoids overflowing merely because the sanitized
        // zero-fee ceiling is above NUMERIC(38,24); the embedded liability itself
        // was range-checked before this comparison.
        var (calculatedValue, calculatedScale) = GetDecimalParts(calculated);
        var (networkValue, networkScale) = GetDecimalParts(networkDifficulty);
        var (rewardValue, rewardScale) = GetDecimalParts(reward);
        var (difficultyValue, difficultyScale) = GetDecimalParts(difficulty);
        var left = calculatedValue * networkValue;
        var right = rewardValue * difficultyValue;
        var leftScale = calculatedScale + networkScale;
        var rightScale = rewardScale + difficultyScale;
        if(leftScale < rightScale)
            left *= BigInteger.Pow(10, rightScale - leftScale);
        else if(rightScale < leftScale)
            right *= BigInteger.Pow(10, leftScale - rightScale);

        return left <= right;
    }

    private static void ValidatePpsTemplateContract(PoolConfig pool,
        bool allowUnavailableTemplate)
    {
        // Recovery may continue after optional template enrichment fails. A present template
        // remains authoritative; live PPS requires an audited synchronous share contract.
        if(pool.Template == null && allowUnavailableTemplate)
            return;

        if(pool.Template?.Family is not (CoinFamily.Bitcoin or
               CoinFamily.BitcoinBlake2b or CoinFamily.Pearl))
            throw new InvalidDataException(
                $"PPS accounting is restricted to the audited Bitcoin-family and Pearl share contracts ({pool.Id})");
    }

    private static (BigInteger Value, int Scale) GetDecimalParts(decimal value)
    {
        var bits = decimal.GetBits(value);
        var magnitude = new BigInteger((uint) bits[0]);
        magnitude |= new BigInteger((uint) bits[1]) << 32;
        magnitude |= new BigInteger((uint) bits[2]) << 64;
        var scale = (bits[3] >> 16) & 0x7F;
        if((bits[3] & int.MinValue) != 0)
            magnitude = -magnitude;
        return (magnitude, scale);
    }

    private static void ValidatePpsCalculatedAmount(string poolId,
        decimal calculated, bool enforceStorageRange)
    {
        if(calculated <= 0)
            throw new InvalidDataException(
                $"PPS credit for pool '{poolId}' is below the supported 24-decimal liability precision");
        if(decimal.Round(calculated, 24, MidpointRounding.ToZero) != calculated)
            throw new InvalidDataException(
                $"PPS liability for pool '{poolId}' exceeds the supported 24-decimal liability precision");
        if(enforceStorageRange &&
           calculated >= PpsCalculatedAmountExclusiveUpperBound)
            throw new InvalidDataException(
                $"PPS liability for pool '{poolId}' exceeds the PostgreSQL NUMERIC(38,24) storage range");
    }

    // Json.NET writes a scale-zero decimal as (for example) 50.0. The v0
    // receipt format hashes decimal text, so the very same amount can acquire
    // a different digest on recovery. Preserve historical hashes; only on a
    // mismatch try the two representations of each whole credit (at most two
    // credits, so at most three alternative hashes). Every other byte is bound.
    internal static bool MatchesPayloadHash(ShareAccountingBatch batch,string committed)
    {
        if(batch.PayloadHash==committed) return true;
        if(batch.PpsCredits.Length is <1 or >2 ||
            batch.PayloadHash!=ComputePayloadHash(batch.AccountingId,batch.Shares,batch.PpsCredits))
            return false;
        var eligible=0;
        var index=0;
        foreach(var credit in batch.PpsCredits.OrderBy(x=>x.PoolId,StringComparer.Ordinal))
        {
            if(credit.CalculatedAmount.Scale<=1 && decimal.Truncate(credit.CalculatedAmount)==credit.CalculatedAmount)
                eligible|=1<<index;
            index++;
        }
        for(var mask=eligible;mask!=0;mask=(mask-1)&eligible)
            if(ComputePayloadHash(batch.AccountingId,batch.Shares,batch.PpsCredits,mask)==committed) return true;
        return false;
    }

    internal static string ComputePayloadHash(Guid accountingId,
        IReadOnlyList<Persistence.Model.Share> shares,
        IReadOnlyList<PpsShareCredit> credits) => ComputePayloadHash(accountingId,shares,credits,0);

    private static string ComputePayloadHash(Guid accountingId,
        IReadOnlyList<Persistence.Model.Share> shares, IReadOnlyList<PpsShareCredit> credits,int wholeAmountMask)
    {
        var builder = new StringBuilder();
        builder.Append(accountingId.ToString("N")).Append('\n');

        foreach(var share in shares.OrderBy(x => x.PoolId, StringComparer.Ordinal))
        {
            builder.Append(share.PoolId).Append('|')
                .Append(share.BlockHeight).Append('|')
                .Append(share.Miner).Append('|').Append(share.Worker).Append('|')
                .Append(share.UserAgent).Append('|').Append(share.IpAddress).Append('|')
                .Append(share.Source).Append('|').Append(share.SessionId).Append('|')
                .Append(share.Difficulty.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(share.ShareDifficulty?.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(share.ActualDifficulty?.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(share.NetworkDifficulty.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(share.AccountingRole).Append('|').Append(share.RewardBasisSatoshis).Append('|')
                .Append(share.Created.ToUniversalTime().Ticks).Append('\n');
        }

        var index=0;
        foreach(var credit in credits.OrderBy(x => x.PoolId, StringComparer.Ordinal))
        {
            // Preserve historical version-0 receipt bytes exactly.
            if(credit.ArithmeticVersion != 0)
                builder.Append("pps-arithmetic|").Append(credit.ArithmeticVersion).Append('\n');
            var amount=credit.CalculatedAmount.ToString(CultureInfo.InvariantCulture);
            if((wholeAmountMask & (1<<index))!=0)
                amount=credit.CalculatedAmount.Scale==0 ? amount+".0" : amount[..^2];
            index++;
            builder.Append("pps|").Append(credit.PoolId).Append('|')
                .Append(credit.Address).Append('|')
                .Append(amount).Append('|')
                .Append(credit.Difficulty.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(credit.NetworkDifficulty.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(credit.RewardBasisSatoshis).Append('|')
                .Append(credit.Created.ToUniversalTime().Ticks)
                .Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(builder.ToString())));
    }
}
