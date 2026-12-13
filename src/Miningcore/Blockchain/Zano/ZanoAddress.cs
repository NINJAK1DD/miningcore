using Miningcore.Configuration;
using Miningcore.Native;
using Miningcore.Payments;
using Miningcore.Stratum;

namespace Miningcore.Blockchain.Zano;

internal enum ZanoAddressKind { Invalid, Standard, Integrated }

internal static class ZanoAddress
{
    internal static ZanoAddressKind Classify(ZanoCoinTemplate coin, ZanoNetworkType? network, string address)
    {
        // Classic CryptoNote payloads only: public keys with no flags and
        // optionally an eight-byte integrated ID. Bound input before native decode.
        if(address is not { Length: >= 95 and <= 119 } || address.Any(c => !char.IsAsciiLetterOrDigit(c)))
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
        if(integrated != 0 && integrated == (test ? coin.AddressPrefixIntegratedTestnet : coin.AddressPrefixIntegrated))
            return ZanoAddressKind.Integrated;
        if(standard != 0 && standard == (test ? coin.AddressPrefixTestnet : coin.AddressPrefix))
            return ZanoAddressKind.Standard;
        return ZanoAddressKind.Invalid;
    }

    internal static bool TryDestination(ZanoCoinTemplate coin, ZanoNetworkType? network, string input,
        out string address, out string paymentId)
    {
        var index = input?.IndexOf(PayoutConstants.PayoutInfoSeperator) ?? -1;
        address = index < 0 ? input : input[..index];
        paymentId = index < 0 ? null : input[(index + 1)..];
        var kind = Classify(coin, network, address);
        return paymentId == null ? kind != ZanoAddressKind.Invalid :
            kind == ZanoAddressKind.Standard && ProofHex.IsExact(paymentId, ZanoConstants.PaymentIdHexLength);
    }
}
