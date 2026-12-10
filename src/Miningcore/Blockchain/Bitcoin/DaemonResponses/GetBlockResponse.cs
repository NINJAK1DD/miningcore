using Newtonsoft.Json;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class Block
{
    public uint Version { get; set; }
    public string Hash { get; set; }
    public string PreviousBlockhash { get; set; }
    public ulong Time { get; set; }
    public uint Height { get; set; }
    public string Bits { get; set; }
    public double Difficulty { get; set; }
    public string Nonce { get; set; }
    public uint Weight { get; set; }
    public uint Size { get; set; }
    public int Confirmations { get; set; }

    [JsonProperty("tx")]
    public string[] Transactions { get; set; }

    [JsonProperty("auxpow")]
    public AuxPow AuxPow { get; set; }
}

public class AuxPow
{
    [JsonProperty("parentblock")]
    [JsonConverter(typeof(ParentHeaderConverter))]
    public string ParentBlock { get; set; }
}

// Json.NET otherwise converts nested numeric tokens to strings before the
// proof validator sees them. A malformed response is unavailable evidence.
internal sealed class ParentHeaderConverter : JsonConverter<string>
{
    public override string ReadJson(JsonReader reader, Type objectType, string existingValue,
        bool hasExistingValue, JsonSerializer serializer) =>
        reader.TokenType == JsonToken.Null ? null :
        reader.TokenType == JsonToken.String ? (string) reader.Value :
            throw new JsonSerializationException("Expected a string DOGE parent header");

    public override void WriteJson(JsonWriter writer, string value, JsonSerializer serializer) =>
        writer.WriteValue(value);
}
