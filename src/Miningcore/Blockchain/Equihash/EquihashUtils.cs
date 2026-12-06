using Miningcore.Configuration;
using Miningcore.Mining;

namespace Miningcore.Blockchain.Equihash;

public static class EquihashUtils
{
    public static string EncodeTarget(double difficulty, EquihashCoinTemplate.EquihashNetworkParams chainConfig) =>
        UInt256ShareTarget.Hex(chainConfig.Diff1BValue, difficulty);
}
