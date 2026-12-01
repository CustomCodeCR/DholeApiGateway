using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class AnalyticsGatewayIntegrationTests
{
    [Fact]
    public void AnalyticsHealthAndApiUseTheSameInternalService()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Dhole.ApiGateway", "appsettings.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var root = Path.Combine(directory!.FullName, "Dhole.ApiGateway");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "appsettings.json")));
        var gateway = document.RootElement.GetProperty("Gateway");
        var route = Assert.Single(gateway.GetProperty("Routes").EnumerateArray().Where(r => r.GetProperty("Prefix").GetString() == "/api/analytics"));
        Assert.False(route.GetProperty("StripPrefix").GetBoolean());
        Assert.Equal("http://analytics-api:8080", route.GetProperty("Destination").GetString());
        Assert.Equal(route.GetProperty("Destination").GetString(), gateway.GetProperty("HealthChecks").GetProperty("analytics").GetString());
        using var registry = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "service-versions.json")));
        var component = Assert.Single(registry.RootElement.GetProperty("services").EnumerateArray().Where(r => r.GetProperty("key").GetString() == "analytics"));
        Assert.Equal("DholeAnalyticsService", component.GetProperty("component").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+$", component.GetProperty("version").GetString()!);
    }
}
