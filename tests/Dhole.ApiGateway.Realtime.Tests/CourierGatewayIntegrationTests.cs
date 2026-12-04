using System.Text.Json;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class CourierGatewayIntegrationTests
{
    [Fact]
    public void CourierRoutesAndReadinessExistWithoutEnvironmentOverrides()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Dhole.ApiGateway", "appsettings.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "Dhole.ApiGateway", "appsettings.json")));
        var gateway = document.RootElement.GetProperty("Gateway");
        var route = Assert.Single(gateway.GetProperty("Routes").EnumerateArray().Where(r => r.GetProperty("Prefix").GetString() == "/api/courier"));
        Assert.False(route.GetProperty("StripPrefix").GetBoolean());
        Assert.Equal("http://courier-api:8080", route.GetProperty("Destination").GetString());
        Assert.Equal(route.GetProperty("Destination").GetString(), gateway.GetProperty("HealthChecks").GetProperty("courier").GetString());
        Assert.Contains("https://courier.logisticacastrofallas.com", document.RootElement.GetProperty("Cors").GetProperty("AllowedOrigins").EnumerateArray().Select(x => x.GetString()));
    }
}
