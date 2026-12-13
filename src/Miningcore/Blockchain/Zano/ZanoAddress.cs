using Miningcore.Configuration;
using Miningcore.Native;

namespace Miningcore.Blockchain.Zano;

internal enum ZanoAddressKind { Invalid, Standard, Integrated }

internal static class ZanoAddress
{
    internal static ZanoAddressKind Classify(ZanoCoinTemplate coin, ZanoNetworkType? network, string address)
    {
        if(string.IsNullOrWhiteSpace(address))
            return ZanoAddressKind.Invalid;
        return Classify(coin, network, CryptonoteBindings.DecodeAddress(address),
            CryptonoteBindings.DecodeIntegratedAddress(address));
    }

    internal static ZanoAddressKind Classify(ZanoCoinTemplate coin, ZanoNetworkType? network, ulong standard, ulong integrated)
    {
        if(network is not (ZanoNetworkType.Main or ZanoNetworkType.Test))
            return ZanoAddressKind.Invalid;

        // Native decode failure is zero, as are omitted optional prefixes.
        var test = network == ZanoNetworkType.Test;
        if(integrated != 0 && (integrated == (test ? coin.AddressPrefixIntegratedTestnet : coin.AddressPrefixIntegrated) ||
            integrated == (test ? coin.AddressV2PrefixIntegratedTestnet : coin.AddressV2PrefixIntegrated) ||
            integrated == (test ? coin.AuditableAddressIntegratedPrefixTestnet : coin.AuditableAddressIntegratedPrefix)))
            return ZanoAddressKind.Integrated;
        if(standard != 0 && (standard == (test ? coin.AddressPrefixTestnet : coin.AddressPrefix) ||
            standard == (test ? coin.AuditableAddressPrefixTestnet : coin.AuditableAddressPrefix)))
            return ZanoAddressKind.Standard;
        return ZanoAddressKind.Invalid;
    }
}
