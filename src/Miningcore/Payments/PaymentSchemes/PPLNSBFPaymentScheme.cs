using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;

namespace Miningcore.Payments.PaymentSchemes;

// The shared window allocator applies the configured finder percentage for PPLNSBF.
public class PPLNSBFPaymentScheme(IConnectionFactory cf, IShareRepository shares,
    IBlockRepository blocks, IBalanceRepository balances) : PPLNSPaymentScheme(cf, shares, blocks, balances)
{
}
