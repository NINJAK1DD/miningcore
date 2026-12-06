using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Beam.DaemonResponses;

public record GetStatusResponse
{
    public string Chainwork { get; set; }
    public string Hash { get; set; }
    [JsonRequired]
    public ulong Height { get; set; }
    
    [JsonPropertyName("peers_count")]
    public int PeersCount { get; set; }
    
    public decimal Timestamp { get; set => field = BeamUtils.ExplorerTimestamp(value); }
}
