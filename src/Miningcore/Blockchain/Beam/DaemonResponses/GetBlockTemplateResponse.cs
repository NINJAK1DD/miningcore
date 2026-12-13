using System.Numerics;
using Miningcore.Serialization;
using Newtonsoft.Json;

namespace Miningcore.Blockchain.Beam.DaemonResponses;

public class BeamBlockTemplate
{
    [JsonProperty("id", Required = Required.Always)]
    public string JobId { get; set; }
    
    [JsonProperty("height", Required = Required.Always)]
    public ulong Height { get; set; }
    
    [JsonIgnore]
    public double Difficulty { get; set; }
    
    [JsonProperty("difficulty", Required = Required.Always)]
    public long PackedDifficulty { get; set; }
    
    [JsonProperty("input", Required = Required.Always)]
    public string Input { get; set; }
    
    // Beamhash version
    // 0: Beam Hash I
    // 1: Beam Hash II
    // 2: Beam Hash III
    public int PowType { get; set; } = 0;
}
