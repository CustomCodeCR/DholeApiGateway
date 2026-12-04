using System.Text;
using Dhole.ApiGateway.Gateway;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class WebHealthProbeTests
{
    [Theory]
    [InlineData("{\"version\":\"0.6.2\"}", "application/json", "0.6.2")]
    [InlineData("<html>error</html>", "text/html", null)]
    [InlineData("<html>error</html>", "application/json", null)]
    [InlineData("{\"version\":\"Healthy\"}", "application/json", null)]
    [InlineData("{}", "application/json", null)]
    public async Task OnlyActualVersionJsonIsAccepted(string body, string mediaType, string? expected)
    {
        using var content = new StringContent(body, Encoding.UTF8, mediaType);
        Assert.Equal(expected, await WebHealthProbe.ReadVersionAsync(content, CancellationToken.None));
    }

    [Fact]
    public async Task OversizedResponseIsRejected()
    {
        using var content = new StringContent(new string(' ', 4097), Encoding.UTF8, "application/json");
        Assert.Null(await WebHealthProbe.ReadVersionAsync(content, CancellationToken.None));
    }
}
