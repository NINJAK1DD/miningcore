using Miningcore.Configuration;
using Miningcore.Native;

namespace Miningcore.Blockchain.Zano;

internal enum ZanoAddressKind { Invalid, Standard, Integrated }

internal static class ZanoAddress
{
    // The pinned wallet refuses integrated destinations that resolve to its
    // own spend/view keys. Text comparison cannot detect that alias.
    internal static ZanoAddressKind Destination(ZanoCoinTemplate coin, ZanoNetworkType? network,
        string address, string poolAddress)
    {
        Span<byte> recipient = stackalloc byte[72];
        var kind = Decode(coin, network, address, recipient);
        if(kind != ZanoAddressKind.Integrated)
            return kind;
        Span<byte> wallet = stackalloc byte[72];
        return Decode(coin, network, poolAddress, wallet) == ZanoAddressKind.Standard &&
            !recipient[..64].SequenceEqual(wallet[..64]) ? kind : ZanoAddressKind.Invalid;
    }

    internal static ZanoAddressKind Classify(ZanoCoinTemplate coin, ZanoNetworkType? network, string address) =>
        Decode(coin, network, address, stackalloc byte[72]);

    private static ZanoAddressKind Decode(ZanoCoinTemplate coin, ZanoNetworkType? network, string address, Span<byte> payload)
    {
        if(address is not { Length: >= 95 and <= 119 } || address.Any(c => !char.IsAsciiLetterOrDigit(c)))
            return ZanoAddressKind.Invalid;

        var prefix = ZanonoteBindings.DecodeAddress(address, payload, out var length);
        if(prefix == 0)
            return ZanoAddressKind.Invalid;
        // Classic spend and view keys (32 bytes each), optionally followed
        // by a nonzero eight-byte ID. HF6 treats zero as no intrinsic ID.
        return length switch
        {
            64 => Classify(coin, network, prefix, 0),
            72 when payload[64..].ContainsAnyExcept((byte)0) => Classify(coin, network, 0, prefix),
            _ => ZanoAddressKind.Invalid
        };
    }

    internal static ZanoAddressKind Classify(ZanoCoinTemplate coin, ZanoNetworkType? network, ulong standard, ulong integrated)
    {
        if(network is not (ZanoNetworkType.Main or ZanoNetworkType.Test))
            return ZanoAddressKind.Invalid;

        // Native decode failure is zero, as are omitted optional prefixes.
        var test = network == ZanoNetworkType.Test;
        if(integrated != 0 && integrated == (test ? coin.AddressPrefixIntegratedTestnet : coin.AddressPrefixIntegrated))
            return ZanoAddressKind.Integrated;
        if(standard != 0 && standard == (test ? coin.AddressPrefixTestnet : coin.AddressPrefix))
            return ZanoAddressKind.Standard;
        return ZanoAddressKind.Invalid;
    }
}
