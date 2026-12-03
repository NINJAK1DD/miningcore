using Miningcore.Mining;

namespace Miningcore.Blockchain.Progpow;

public static class ProgpowUtils
{
    public static string FiroEncodeTarget(double difficulty) =>
        UInt256ShareTarget.Hex(FiroConstants.Diff1B, difficulty);

    public static string RavencoinEncodeTarget(double difficulty) =>
        UInt256ShareTarget.Hex(RavencoinConstants.Diff1B, difficulty);
}
