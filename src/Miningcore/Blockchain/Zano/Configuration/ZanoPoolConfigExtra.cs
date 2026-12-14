using Miningcore.Configuration;

namespace Miningcore.Blockchain.Zano.Configuration;

public class ZanoPoolConfigExtra
{
    /// <summary>
    /// Expected daemon network: mainnet (default) or testnet. ZanoDeployment
    /// validates the raw setting before any extension-data type coercion.
    /// </summary>
    public string ZanoNetwork { get; set; }

    /// <summary>
    /// Base directory for generated DAGs
    /// </summary>
    public string DagDir { get; set; }

    /// <summary>
    /// Blocktemplate stream published via ZMQ
    /// </summary>
    public ZmqPubSubEndpointConfig BtStream { get; set; }
}
