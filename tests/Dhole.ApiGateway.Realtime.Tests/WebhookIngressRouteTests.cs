using Xunit;
using Dhole.ApiGateway.Gateway;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text;
namespace Dhole.ApiGateway.Realtime.Tests;
public sealed class WebhookIngressRouteTests
{
    [Theory]
    [InlineData("/api/webhooks/oauth/token")]
    [InlineData("/api/webhooks/maersk/booking-status")]
    public void Webhook_ingress_uses_downstream_provider_authorization(string path)
    {
        Assert.Null(SystemAccessMiddleware.RequiredSystem(new PathString(path)));
    }
    [Theory]
    [InlineData("application/x-www-form-urlencoded", "grant_type=client_credentials&client_id=fixture&client_secret=fixture")]
    [InlineData("application/json", "{\"fixture\":true}")]
    public async Task Proxy_preserves_body_and_content_headers(string contentType, string body)
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/webhooks/oauth/token";
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = contentType;
        context.Request.Headers["Content-Language"] = "en";
        context.Request.Headers.Authorization = "Basic Zml4dHVyZTpmaXh0dXJl";
        context.Response.Body = new MemoryStream();
        var middleware = new GatewayProxyMiddleware(_ => throw new InvalidOperationException("Unrouted"),
            new FixedClientFactory(client), Options.Create(new GatewayOptions
            {
                Routes = [new GatewayRoute { Prefix = "/api/webhooks/", Destination = "http://integrations-api:8080" }]
            }), NullLogger<GatewayProxyMiddleware>.Instance);
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(body, handler.Body);
        Assert.Equal(contentType, handler.ContentType);
        Assert.Equal((long)bytes.Length, handler.Length);
        Assert.Equal("en", handler.Language);
        Assert.Equal("Basic Zml4dHVyZTpmaXh0dXJl", handler.Authorization);
    }

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? Body, ContentType, Language, Authorization;
        public long? Length;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ContentType = request.Content!.Headers.ContentType?.MediaType;
            Length = request.Content.Headers.ContentLength;
            Language = request.Content.Headers.ContentLanguage.SingleOrDefault();
            Authorization = request.Headers.Authorization?.ToString();
            Body = await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    [Fact]
    public void Management_remains_erp_scoped()
    {
        Assert.Equal("erp",SystemAccessMiddleware.RequiredSystem(new PathString("/api/integrations/webhooks/subscriptions")));
    }
}
