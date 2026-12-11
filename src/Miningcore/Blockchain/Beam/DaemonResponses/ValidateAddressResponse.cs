using Newtonsoft.Json;
using Miningcore.Rpc;

namespace Miningcore.Blockchain.Beam.DaemonResponses;

public class ValidateAddressResponse
{
    [JsonProperty("is_valid", Required = Required.Always)]
    public bool IsValid { get; set; }
    [JsonProperty("is_mine")]
    public bool IsMine { get; set; }
    public string Type { get; set; } = null;
    public int Payments { get; set; } = 0;

    // Unknown is distinct from a conclusive refusal at login; neither permits a send.
    internal static (bool? Valid, bool Offline) Interpret(RpcResponse<ValidateAddressResponse> result)
    {
        if(result?.Error != null || result?.Response is not {} response) return (null, false);
        var offline = string.Equals(response.Type, "offline", StringComparison.OrdinalIgnoreCase);
        return (response.IsValid && (!offline || response.Payments > 0), offline);
    }
}
