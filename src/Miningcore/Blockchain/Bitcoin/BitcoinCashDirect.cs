using System.Runtime.CompilerServices;
using Miningcore.Blockchain.Bitcoin.Configuration;
using BlockTemplate = Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Rpc;
using NBitcoin;
using Newtonsoft.Json.Linq;
using NLog;

namespace Miningcore.Blockchain.Bitcoin;

internal static class BitcoinCashDirect
{
    // Bitcoin and BCH share genesis. Use the first divergent mainnet block.
    internal const string ForkHash = "000000000000000000651ef99cb9fcbe0dadde1d424bd9f15ff20136191a5eec";
    internal const int MaximumBytes = BitcoinDirectSubmission.MaximumSerializedBlockHexLength / 2;

    internal static void NotifyQuarantine(ILogger logger, IMessageBus messageBus, string poolId, long blockId,
        bool replay = false)
    {
        var subject = replay ? "BCH direct replay quarantined" : "BCH direct settlement requires reconciliation";
        var guidance = $"Pool {poolId}, block ID {blockId}: BCH direct evidence requires reconciliation. " +
            "Withhold settlement; compare the stored block, height and ordered coinbase outputs " +
            "against an independent BCHN node. Do not send a replacement wallet payment.";
        logger.Error(guidance);
        try
        {
            messageBus.SendMessage(new AdminNotification(subject, guidance,
                AdminNotificationImportance.FinancialOrSecurity, poolId));
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "BitcoinCashDirect.NotifyQuarantine", failure: ex);
        }
    }

    internal static void ValidateConfiguration(PoolConfig pool)
    {
        var extra = pool.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>();
        if(pool.Template is not BitcoinTemplate { Family: CoinFamily.Bitcoin, Symbol: "BCH",
                CanonicalName: "Bitcoin-Cash" } || pool.Coin != "bitcoin-cash" ||
            pool.Template.Source != Path.Combine(AppContext.BaseDirectory, "coins.json") ||
            pool.Extra == null || !pool.Extra.TryGetValue("addressType", out var addressType) ||
            addressType?.ToString() != "BCash" ||
            extra?.AddressType != BitcoinAddressType.BCash || extra.HasLegacyDaemon == true ||
            extra.CoinbaseTxComment != null ||
            extra.BtStream != null || extra.GBTArgs != null || extra.Bip54Coinbase.HasValue ||
            pool.Daemons?.Length != 1 || pool.Daemons[0] is not { Port: > 0 and <= 65535 } daemon ||
            string.IsNullOrWhiteSpace(daemon.Host))
            throw new PoolStartupException($"Pool '{pool.Id}' direct BCH SOLO requires the bundled bitcoin-cash " +
                "template, addressType BCash and one BCHN daemon without custom template sources", pool.Id);

        try
        {
            if(extra.MaxActiveJobs is <= 0 or > 64 ||
               pool.BlockRefreshInterval is < 0 or > 60_000 ||
               pool.JobRebroadcastTimeout is < 0 or > 60 ||
               pool.BlockRefreshInterval == 0 && pool.JobRebroadcastTimeout == 0)
                throw new PoolStartupException($"Pool '{pool.Id}' direct BCH requires 1–64 active jobs and a positive periodic block refresh (milliseconds) or job rebroadcast (seconds), each at most 60 seconds", pool.Id);
            var network = NetworkFor(pool.Address);
            Destination(pool.Address, network);
            if(pool.RewardRecipients?.Any(r => r != null && decimal.Round(r.Percentage, 8) != r.Percentage) == true)
                throw new PoolStartupException($"Pool '{pool.Id}' direct BCH fee percentages support at most eight decimal places", pool.Id);
            BitcoinDirectCoinbase.ValidateRecipients(pool.RewardRecipients, address => Destination(address, network));
        }
        catch(Exception ex) when(ex is InvalidDataException or FormatException or ArgumentException)
        {
            throw new PoolStartupException($"Pool '{pool.Id}' needs valid distinct BCH direct payout recipients " +
                "and a pool address in canonical P2PKH CashAddr format on one network", pool.Id, ex);
        }
    }

    internal static bool ValidLogin(string value)
    {
        if(string.IsNullOrEmpty(value) || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return false;
        var dot = value.IndexOf('.');
        return dot < 0 || dot > 0 && dot < value.Length - 1 && dot == value.LastIndexOf('.');
    }

    internal static Network NetworkFor(string address) =>
        address?.StartsWith("bitcoincash:", StringComparison.Ordinal) == true ? Network.Main :
        address?.StartsWith("bchreg:", StringComparison.Ordinal) == true ? Network.RegTest :
        throw new InvalidDataException("Expected a prefixed BCH mainnet or regtest CashAddr");

    internal static IDestination Destination(string address, Network network)
    {
        var prefix = network == Network.Main ? "bitcoincash:" : "bchreg:";
        if(NetworkFor(address) != network || address.Length != prefix.Length + 42 ||
            address[prefix.Length] != 'q' || address.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or ':')))
            throw new InvalidDataException("Expected canonical BCH P2PKH CashAddr on the active network");

        try
        {
            return BitcoinUtils.BCashAddressToDestination(address, network);
        }
        catch(Exception ex) when(ex is FormatException or ArgumentException)
        {
            throw new InvalidDataException("Invalid BCH CashAddr checksum or payload", ex);
        }
    }

    // The miner and short-lived payout handlers share a pool configuration.
    // Do not retain retired pools, or let a delayed success clear a newer outage.
    private sealed class RpcHealth { internal RpcOutage Outage; }
    private sealed class RpcOutage(long started)
    {
        private long lastLog = started;

        // Keep the outage instance stable: a reminder must not invalidate an
        // in-flight recovery check. Never catch up missed hours in a burst.
        internal bool TryClaimReminder(TimeProvider clock, long now)
        {
            var last = Interlocked.Read(ref lastLog);
            return clock.GetElapsedTime(last, now) >= TimeSpan.FromHours(1) &&
                Interlocked.CompareExchange(ref lastLog, now, last) == last;
        }
    }

    private static readonly ConditionalWeakTable<PoolConfig, RpcHealth> Health = new();
    internal sealed class RpcDisabledException() : TimeoutException("BCHN RPC disabled");

    internal static async Task VerifyNodeAsync(PoolConfig pool, RpcClient rpc, ILogger logger,
        IMessageBus messageBus, CancellationToken ct, bool forMining = true, TimeProvider timeProvider = null)
    {
        var network = NetworkFor(pool.Address);
        var main = network == Network.Main;
        var requests = new List<RpcRequest>
        {
            new RpcRequest("getnetworkinfo"),
            new RpcRequest("getblockchaininfo"),
            new RpcRequest("getblockhash", new object[] { main ? 478559 : 0 }),
            new RpcRequest("validateaddress", new[] { pool.Address }),
        };
        if(forMining)
            requests.Add(new RpcRequest("getmininginfo"));
        var health = Health.GetOrCreateValue(pool);
        var previous = Volatile.Read(ref health.Outage);
        var results = await rpc.ExecuteBatchAsync(logger, ct, requests.ToArray());
        ct.ThrowIfCancellationRequested();

        // A transport failure or daemon warm-up must not be interpreted as a
        // contradictory chain identity. In-flight valid proofs remain owned.
        if(results?.Any(x => x.Error?.Code == -100) == true)
        {
            var clock = timeProvider ?? TimeProvider.System;
            var now = clock.GetTimestamp();
            var outage = Interlocked.CompareExchange(ref health.Outage, new RpcOutage(now), null);
            if(outage == null)
            {
                const string reason = "BCHN RPC expired or disabled (-100)";
                var guidance = $"Pool {pool.Id}: {reason}. Check daemon expiry and restore a qualified BCHN " +
                    "endpoint on the original chain before resuming direct work and reconciliation.";
                logger.Error(guidance);
                try
                {
                    messageBus.SendMessage(new AdminNotification(reason, guidance,
                        AdminNotificationImportance.FinancialOrSecurity, pool.Id));
                }
                catch(Exception ex)
                {
                    RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "BitcoinCashDirect.NotifyRpcDisabled", failure: ex);
                }
            }
            else if(outage.TryClaimReminder(clock, now) && Volatile.Read(ref health.Outage) == outage)
                logger.Warn($"Pool {pool.Id}: BCHN RPC still disabled (-100). Check daemon expiry and restore " +
                    "a qualified endpoint on the original chain.");
            throw new RpcDisabledException();
        }
        if(results == null || results.Any(x => x.Error?.Code is -500 or -28))
            throw new TimeoutException("BCHN identity temporarily unavailable");

        if(results.Length != requests.Count || results.Any(x => x.Error != null || x.Response == null) ||
            forMining && results[0].Response["subversion"]?.Value<string>() != "/Bitcoin Cash Node:29.2.0/" ||
            results[1].Response["chain"]?.Value<string>() != (main ? "main" : "regtest") ||
            results[2].Response.Value<string>() != (main ? ForkHash : Network.RegTest.GetGenesis().GetHash().ToString()) ||
            results[3].Response["isvalid"]?.Type != JTokenType.Boolean ||
            !results[3].Response.Value<bool>("isvalid") ||
            results[3].Response.Value<string>("scriptPubKey") != Destination(pool.Address, network).ScriptPubKey.ToHex())
            throw new InvalidOperationException($"Pool '{pool.Id}' cannot verify BCHN chain, pool script or qualified mining version");
        if(forMining && (results[4].Response["miningblocksizelimit"]?.Type != JTokenType.Integer ||
            results[4].Response.Value<long>("miningblocksizelimit") is <= 0 or > 3_900_000))
        {
            logger.Error("Direct BCH requires BCHN -blockmaxsize=3900000 or lower; check getmininginfo.miningblocksizelimit");
            throw new InvalidOperationException($"Pool '{pool.Id}' requires BCHN -blockmaxsize=3900000 or lower for durable direct submission");
        }
        if(previous != null)
            Interlocked.CompareExchange(ref health.Outage, null, previous);
    }

    // The full canonical CashAddr is already committed as the finder. Do not
    // infer the original chain from a mutable pool flag or a bare P2PKH script.
    internal static bool IsCashFinder(string miner) =>
        miner?.StartsWith("bitcoincash:", StringComparison.Ordinal) == true ||
        miner?.StartsWith("bchreg:", StringComparison.Ordinal) == true;

    // Offline recovery retains only the original reward terms, not live RPC
    // credentials. Never infer a journal's network from the current opt-in flag.
    internal static void VerifyJournalBinding(PoolConfig pool, string finder)
    {
        if(pool.Coin != "bitcoin-cash" && !IsCashFinder(finder))
            return;

        if(pool.Coin != "bitcoin-cash" || !IsCashFinder(finder))
            throw new InvalidDataException("Direct BCH journal requires its original bitcoin-cash pool and finder");

        var address = pool.RecoveryRewardTerms?["address"]?.ToString() ?? pool.Address;
        var network = NetworkFor(address);
        Destination(address, network);
        Destination(finder, network);
    }

    internal static void VerifyBinding(PoolConfig pool, Persistence.Model.Block block)
    {
        if(pool?.Coin == "bitcoin-cash" && !IsCashFinder(block.Miner))
            throw new InvalidDataException("BCH settlement has lost its prefixed finder");
        var cash = IsCashFinder(block.Miner);
        if(cash != (pool?.Coin == "bitcoin-cash") ||
            cash && (pool.Id != block.PoolId || NetworkFor(pool.Address) != NetworkFor(block.Miner)))
            throw new InvalidDataException("Direct settlement chain or pool differs from its original finder");
    }

    // BCHN 29.2.0 chainparams.cpp: buried BIP34/66/65 activation heights.
    internal static void ValidateHeaderVersion(long version, ulong height, Network network)
    {
        var minimum = network == Network.Main
            ? height >= 388381 ? 4 : height >= 363725 ? 3 : height >= 227931 ? 2 : 1
            : network == Network.RegTest
                ? height >= 1351 ? 4 : height >= 1251 ? 3 : 1
                : throw new InvalidDataException("Unsupported BCH network");
        if(version < minimum || version > int.MaxValue)
            throw new InvalidDataException("Invalid BCH block version for the network and height");
    }

    internal static void ValidateReplay(Block block, ulong height, Network network)
    {
        ValidateHeaderVersion(block.Header.Version, height, network);
        if(height is 0 or > uint.MaxValue || !block.Header.CheckProofOfWork())
            throw new InvalidDataException("Invalid direct BCH candidate height or proof");

        var coinbase = block.Transactions[0];
        if(!coinbase.IsCoinBase || coinbase.HasWitness || coinbase.Version is not (1 or 2) ||
            coinbase.GetSerializedSize() is < 100 or > 1_000_000 ||
            coinbase.Inputs[0].ScriptSig.Length is < 2 or > 100 ||
            !coinbase.Inputs[0].ScriptSig.ToBytes().AsSpan().StartsWith(new Script(Op.GetPushOp((long) height)).ToBytes()))
            throw new InvalidDataException("BCH coinbase does not commit the reserved height");

        var maximumTarget = network == Network.Main ? new Target(0x1d00ffff) :
            network == Network.RegTest ? new Target(0x207fffff) :
            throw new InvalidDataException("Unsupported BCH replay network");
        if(block.Header.Bits.ToUInt256() > maximumTarget.ToUInt256())
            throw new InvalidDataException("BCH replay target exceeds network ceiling");
        string previous = null;
        foreach(var tx in block.Transactions.Skip(1))
        {
            var id = tx.GetHash().ToString();
            if(tx.HasWitness || tx.IsCoinBase || tx.Version is not (1 or 2) ||
                tx.GetSerializedSize() is < 65 or > 1_000_000 ||
                string.CompareOrdinal(previous, id) >= 0)
                throw new InvalidDataException("Invalid BCH replay transaction or canonical ordering");
            previous = id;
        }
    }

    internal static void ValidateEvidence(string miner, string script, long? amount, string recipients,
        string hex, long? gross)
    {
        if(!IsCashFinder(miner))
            return;

        try
        {
            var network = NetworkFor(miner);
            var expected = Newtonsoft.Json.JsonConvert.DeserializeObject<BitcoinDirectCoinbaseOutput[]>(recipients);
            if(expected == null || expected.Length > BitcoinDirectCoinbase.MaximumRecipientOutputs ||
                Destination(miner, network).ScriptPubKey.ToHex() != script || amount is not > 0)
                throw new InvalidDataException("Invalid direct BCH finder evidence");

            var scripts = new HashSet<string>(StringComparer.Ordinal) { script };
            var outputs = string.IsNullOrEmpty(hex) ? null : Block.Parse(hex, network).Transactions[0].Outputs;
            if(outputs != null && (outputs.Count != expected.Length + 1 ||
                outputs[0].Value.Satoshi != amount || outputs[0].ScriptPubKey.ToHex() != script))
                throw new InvalidDataException("BCH finder differs from committed coinbase");

            var total = amount.Value;
            for(var i = 0; i < expected.Length; i++)
            {
                var fee = expected[i];
                if(fee == null || fee.AmountSatoshis <= 0 || !scripts.Add(fee.ScriptPubKey) ||
                    Destination(fee.Address, network).ScriptPubKey.ToHex() != fee.ScriptPubKey ||
                    outputs != null && (outputs[i + 1].Value.Satoshi != fee.AmountSatoshis ||
                        outputs[i + 1].ScriptPubKey.ToHex() != fee.ScriptPubKey))
                    throw new InvalidDataException("Invalid BCH recipient evidence");
                total = checked(total + fee.AmountSatoshis);
            }
            if(total != gross)
                throw new InvalidDataException("BCH reward evidence does not balance");
        }
        catch(Exception ex) when(ex is not InvalidDataException)
        {
            throw new InvalidDataException("Malformed direct BCH evidence", ex);
        }
    }

    // Check the pinned RPC shape before Json.NET can coerce a fractional or
    // quoted satoshi amount, or bind an alternate spelling over a checked key.
    internal static BlockTemplate ReadTemplate(JToken token)
    {
        if(token is not JObject raw ||
            raw.Properties().Any(p => p.Name is not ("version" or "height" or "previousblockhash" or
                "coinbasevalue" or "coinbaseaux" or "transactions" or "target" or "bits" or "curtime" or
                "mintime" or "noncerange" or "sizelimit" or "sigoplimit" or "mutable" or "capabilities" or "longpollid")) ||
            raw["coinbaseaux"] is not JObject aux || aux.Count != 1 || aux["flags"]?.Type != JTokenType.String ||
            aux.Value<string>("flags") != "" || raw["transactions"] is not JArray transactions ||
            transactions.Any(tx => tx is not JObject item || item["data"]?.Type != JTokenType.String ||
                item["txid"]?.Type != JTokenType.String || item["hash"]?.Type != JTokenType.String ||
                item.Properties().Any(p => p.Name is not ("data" or "txid" or "hash" or "fee" or "sigops")) ||
                item["sigops"]?.Type != JTokenType.Integer || item.Value<long>("sigops") < 0))
            throw new InvalidDataException("Unsupported BCHN template or coinbase requirements");

        foreach(var name in new[] { "version", "height", "coinbasevalue", "curtime", "mintime", "sizelimit", "sigoplimit" })
            if(raw[name]?.Type != JTokenType.Integer || raw.Value<long>(name) <= 0)
                throw new InvalidDataException($"Missing or invalid BCHN {name}");

        var remainingSigOps = raw.Value<long>("sigoplimit");
        foreach(var entry in transactions.Cast<JObject>())
        {
            var sigOps = entry.Value<long>("sigops");
            if(sigOps > 3000 || sigOps > remainingSigOps)
                throw new InvalidDataException("BCHN transaction sigops exceed the block limit");
            remainingSigOps -= sigOps;
        }

        if(raw["previousblockhash"]?.Type != JTokenType.String ||
            raw.Value<string>("previousblockhash") is not { Length: 64 } parent || !parent.All(Uri.IsHexDigit) ||
            raw["bits"]?.Type != JTokenType.String || raw.Value<string>("bits") is not { Length: 8 } bits ||
            !uint.TryParse(bits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var compact) ||
            (compact & 0x00800000) != 0 || new Target(compact).ToCompact() != compact ||
            raw["target"]?.Type != JTokenType.String || new Target(compact).ToUInt256().ToString() != raw.Value<string>("target") ||
            raw.Value<string>("noncerange") != "00000000ffffffff" ||
            raw.Value<long>("curtime") < raw.Value<long>("mintime") ||
            raw.Value<long>("coinbasevalue") > 21_000_000L * 100_000_000 ||
            new Target(compact).ToUInt256() > new Target(0x207fffff).ToUInt256() ||
            raw.Value<long>("version") is < 1 or > 0x7fffffff)
            throw new InvalidDataException("Invalid BCHN parent, target, time or block reward");

        return raw.ToObject<BlockTemplate>();
    }

    // BCHN reports a byte budget, not BIP141 weights. Validate the ordered
    // transaction vector once before publication, not once per miner.
    internal static long ValidateTemplate(BlockTemplate template, Network network)
    {
        if(template.ValidatedCashBytes >= 0)
            return template.ValidatedCashBytes;

        if(template.Transactions == null || template.Height == 0 ||
            template.DefaultWitnessCommitment != null || template.CommunityAutonomousValue != 0 ||
            template.CommunityAutonomousAddress != null || template.OdoKey != null || template.Rules?.Length > 0 ||
            template.Extra?.TryGetValue("sizelimit", out var limit) != true ||
            limit is not long and not int || Convert.ToInt64(limit) <= 0 ||
            template.Extra.Keys.Any(key => key is not ("capabilities" or "longpollid" or "mintime" or
                "mutable" or "sigoplimit" or "sizelimit")))
            throw new InvalidDataException("Unsupported BCHN coinbase or template limits");

        var maximumTarget = network == Network.Main ? new Target(0x1d00ffff) : new Target(0x207fffff);
        ValidateHeaderVersion(template.Version, template.Height, network);
        if(!uint.TryParse(template.Bits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var bits) ||
            new Target(bits).ToUInt256() > maximumTarget.ToUInt256())
            throw new InvalidDataException("BCH template target exceeds network ceiling or version is invalid");
        long bytes = 0;
        string previous = null;
        foreach(var entry in template.Transactions)
        {
            if(string.IsNullOrEmpty(entry?.Data) || entry.Data.Length is < 130 or > 2_000_000 ||
                (bytes += entry.Data.Length / 2) > MaximumBytes)
                throw new InvalidDataException("BCH template exceeds the durable outbox byte budget");

            var tx = Transaction.Parse(entry.Data, network);
            var id = tx.GetHash().ToString();
            if(tx.HasWitness || tx.IsCoinBase || tx.Version is not (1 or 2) ||
                tx.GetSerializedSize() is < 65 or > 1_000_000 || tx.ToHex() != entry.Data ||
                entry.TxId != id || entry.Hash != id ||
                string.CompareOrdinal(previous, id) >= 0)
                throw new InvalidDataException("Invalid BCH transaction serialization, id or canonical ordering");
            previous = id;
        }

        template.CashSizeLimit = Math.Min(MaximumBytes, Convert.ToInt64(limit));
        return template.ValidatedCashBytes = bytes;
    }
}
