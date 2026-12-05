using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Rest;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamExplorerTimestampTests
{
    [Theory]
    [InlineData("1796393352")]
    [InlineData("1796393352.0")]
    [InlineData("1796393352.125")]
    [InlineData("\"1796393352\"")]
    [InlineData("0")]
    [InlineData("18446744073709551615")]
    public async Task ExplorerResponsesPreserveSeconds(string token)
    {
        using var http = new HttpClient(new Explorer(token));
        var client = new SimpleRestClient(http, "http://localhost");
        var expected = decimal.Parse(token.Trim('"'), CultureInfo.InvariantCulture);
        Assert.Equal(expected, (await client.Get<GetStatusResponse>("status", CancellationToken.None)).Timestamp);
        Assert.Equal(expected, (await client.Get<GetBlockResponse>("block?height=2", CancellationToken.None)).Timestamp);
    }

    [Theory]
    [InlineData("-0.125")]
    [InlineData("18446744073709551616")]
    [InlineData("\"NaN\"")]
    public async Task InvalidSecondsFailBothResponseTypes(string token)
    {
        using var http = new HttpClient(new Explorer(token));
        var client = new SimpleRestClient(http, "http://localhost");
        await Assert.ThrowsAsync<JsonException>(() => client.Get<GetStatusResponse>("status", CancellationToken.None));
        await Assert.ThrowsAsync<JsonException>(() => client.Get<GetBlockResponse>("block?height=2", CancellationToken.None));
    }

    private sealed class Explorer(string timestamp) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent($$"""{"height":2,"timestamp":{{timestamp}}}""")
            });
    }
}
