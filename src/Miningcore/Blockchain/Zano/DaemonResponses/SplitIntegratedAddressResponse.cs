using Newtonsoft.Json;

namespace Miningcore.Blockchain.Zano.DaemonResponses;

[Obsolete("Legacy Zano response type; not used for settlement. Inspect the original wallet result instead.")]
public class SplitIntegratedAddressResponse
{
    [JsonProperty("standard_address")]
    public string StandardAddress { get; set; }

    /// <summary>
    /// Hex-encoded payment id
    /// </summary>
    [JsonProperty("payment_id")]
    public string Payment { get; set; }
}
