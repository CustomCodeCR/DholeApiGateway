using System.Security.Claims;
using System.Text.Json;
using Dhole.ApiGateway.Gateway;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class MonitoringSnapshotTests
{
    [Fact]
    public void OnlyAuthenticatedMonitoringOperatorsCanRead()
    {
        Assert.False(MonitoringSnapshot.CanRead(new ClaimsPrincipal()));
        Assert.False(MonitoringSnapshot.CanRead(new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope","pricing.rates.view")], "jwt"))));
        Assert.True(MonitoringSnapshot.CanRead(new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope","monitoring.services.view")], "jwt"))));
        Assert.True(MonitoringSnapshot.CanRead(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role,"SuperAdmin")], "jwt"))));
    }

    [Fact]
    public async Task SnapshotMustBeFreshAndEnvironmentBound()
    {
        var path = Path.GetTempFileName();
        var now = DateTimeOffset.UtcNow;
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new {
                schemaVersion = 1, environment = "dhole-staging", checkedAt = now,
                checks = new Dictionary<string,object>(), incidents = Array.Empty<object>()
            }));
            Assert.NotNull(await MonitoringSnapshot.ReadAsync(path, "dhole-staging", now, CancellationToken.None));
            Assert.Null(await MonitoringSnapshot.ReadAsync(path, "dhole", now, CancellationToken.None));
            Assert.Null(await MonitoringSnapshot.ReadAsync(path, "dhole-staging", now.AddMinutes(3), CancellationToken.None));
            await File.WriteAllTextAsync(path, "not json");
            Assert.Null(await MonitoringSnapshot.ReadAsync(path, "dhole-staging", now, CancellationToken.None));
        }
        finally { File.Delete(path); }
    }
}
