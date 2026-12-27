using Miningcore.Blockchain.Bitcoin.Configuration;
using BlockTemplate = Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Mining;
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
            pool.Daemons?.Length != 1)
            throw new PoolStartupException($"Pool '{pool.Id}' direct BCH SOLO requires the bundled bitcoin-cash " +
                "template, addressType BCash and one BCHN daemon without custom template sources", pool.Id);

        try
        {
            var network = NetworkFor(pool.Address);
            Destination(pool.Address, network);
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

    internal static async Task VerifyNodeAsync(PoolConfig pool, RpcClient rpc, ILogger logger, CancellationToken ct)
    {
        var network = NetworkFor(pool.Address);
        var main = network == Network.Main;
        var results = await rpc.ExecuteBatchAsync(logger, ct,
            new RpcRequest("getnetworkinfo"),
            new RpcRequest("getblockchaininfo"),
            new RpcRequest("getblockhash", new object[] { main ? 478559 : 0 }),
            new RpcRequest("validateaddress", new[] { pool.Address }));
        ct.ThrowIfCancellationRequested();

        if(results.Length != 4 || results.Any(x => x.Error != null || x.Response == null) ||
            results[0].Response["subversion"]?.Value<string>() != "/Bitcoin Cash Node:29.2.0/" ||
            results[1].Response["chain"]?.Value<string>() != (main ? "main" : "regtest") ||
            results[2].Response.Value<string>() != (main ? ForkHash : Network.RegTest.GetGenesis().GetHash().ToString()) ||
            results[3].Response["isvalid"]?.Type != JTokenType.Boolean ||
            !results[3].Response.Value<bool>("isvalid") ||
            results[3].Response.Value<string>("scriptPubKey") != Destination(pool.Address, network).ScriptPubKey.ToHex())
            throw new InvalidOperationException($"Pool '{pool.Id}' cannot verify BCHN 29.2.0, chain and pool script");
    }

    // The full canonical CashAddr is already committed as the finder. Do not
    // infer the original chain from a mutable pool flag or a bare P2PKH script.
    internal static void VerifyBinding(PoolConfig pool, Persistence.Model.Block block)
    {
        var cash = block.Miner?.StartsWith("bitcoincash:", StringComparison.Ordinal) == true ||
            block.Miner?.StartsWith("bchreg:", StringComparison.Ordinal) == true;
        if(cash != (pool?.Coin == "bitcoin-cash") ||
            cash && (pool.Id != block.PoolId || NetworkFor(pool.Address) != NetworkFor(block.Miner)))
            throw new InvalidOperationException("Direct settlement chain or pool differs from its original finder");
    }

    internal static void ValidateEvidence(string miner, string script, long? amount, string recipients,
        string hex, long? gross)
    {
        if(miner?.StartsWith("bitcoincash:", StringComparison.Ordinal) != true &&
            miner?.StartsWith("bchreg:", StringComparison.Ordinal) != true)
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

    // BCHN reports a byte budget, not BIP141 weights. Validate the ordered
    // transaction vector once before publication, not once per miner.
    internal static long ValidateTemplate(BlockTemplate template, Network network)
    {
        if(template.ValidatedCashBytes >= 0)
            return template.ValidatedCashBytes;

        if(template.Transactions == null || template.Height == 0 ||
            template.DefaultWitnessCommitment != null || template.CommunityAutonomousValue != 0 ||
            template.Extra?.TryGetValue("sizelimit", out var limit) != true ||
            limit is not long and not int || Convert.ToInt64(limit) <= 0 ||
            template.Extra.Keys.Any(key => key is not ("capabilities" or "longpollid" or "mintime" or
                "mutable" or "sigoplimit" or "sizelimit")))
            throw new InvalidDataException("Unsupported BCHN coinbase or template limits");

        long bytes = 0;
        string previous = null;
        foreach(var entry in template.Transactions)
        {
            if(string.IsNullOrEmpty(entry?.Data) || entry.Data.Length > MaximumBytes * 2 ||
                (bytes += entry.Data.Length / 2) > MaximumBytes)
                throw new InvalidDataException("BCH template exceeds the durable outbox byte budget");

            var tx = Transaction.Parse(entry.Data, network);
            var id = tx.GetHash().ToString();
            if(tx.HasWitness || tx.IsCoinBase || tx.ToHex() != entry.Data ||
                entry.TxId != id || entry.Hash != id ||
                string.CompareOrdinal(previous, id) >= 0)
                throw new InvalidDataException("Invalid BCH transaction serialization, id or canonical ordering");
            previous = id;
        }

        template.CashSizeLimit = Math.Min(MaximumBytes, Convert.ToInt64(limit));
        return template.ValidatedCashBytes = bytes;
    }
}
