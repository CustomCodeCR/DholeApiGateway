using System.Security.Claims;
using StackExchange.Redis;

namespace Dhole.ApiGateway.Gateway;

public sealed record MonitoringSubscriptionRequest(bool Enabled);

public sealed class MonitoringSubscriptions(IConfiguration config) : IAsyncDisposable
{
    private readonly SemaphoreSlim connectionLock = new(1, 1);
    private ConnectionMultiplexer? connection;

    public static string? UserId(ClaimsPrincipal principal)
    {
        var value = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        return Guid.TryParse(value, out var id) && id != Guid.Empty ? id.ToString("D") : null;
    }
    public static string KeyFor(string environment) =>
        environment is "dhole" or "dhole-staging" ? "dhole.monitoring:subscribers:" + environment
            : throw new InvalidOperationException("Invalid monitoring environment");

    private async Task<IDatabase> GetDatabaseAsync(CancellationToken ct)
    {
        if (connection is not null) return connection.GetDatabase();
        await connectionLock.WaitAsync(ct);
        try
        {
            if (connection is null)
            {
                var options = ConfigurationOptions.Parse(config["DHOLE_MONITOR_REDIS_CONNECTION"] ?? "redis:6379");
                options.AbortOnConnectFail = false;
                options.ConnectTimeout = 3000;
                options.AsyncTimeout = 3000;
                options.SyncTimeout = 3000;
                connection = await ConnectionMultiplexer.ConnectAsync(options);
            }
            return connection.GetDatabase();
        }
        finally { connectionLock.Release(); }
    }

    public async Task<bool> IsSubscribedAsync(string userId, CancellationToken ct)
    {
        var database = await GetDatabaseAsync(ct);
        return await database.SetContainsAsync(KeyFor(config["DHOLE_MONITOR_ENVIRONMENT"] ?? "dhole"), userId).WaitAsync(ct);
    }
    public async Task SetAsync(string userId, bool enabled, CancellationToken ct)
    {
        var database = await GetDatabaseAsync(ct);
        var key = KeyFor(config["DHOLE_MONITOR_ENVIRONMENT"] ?? "dhole");
        if (enabled) await database.SetAddAsync(key, userId).WaitAsync(ct);
        else await database.SetRemoveAsync(key, userId).WaitAsync(ct);
    }
    public async ValueTask DisposeAsync()
    {
        if (connection is not null) await connection.DisposeAsync();
        connectionLock.Dispose();
    }
}
