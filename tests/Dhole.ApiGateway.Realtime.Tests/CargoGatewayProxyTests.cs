using Xunit;
using Dhole.ApiGateway.Gateway;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class CargoGatewayProxyTests
{
    [Theory]
    [InlineData("GET","documents/v2/cargo-snapshots",200)]
    [InlineData("POST","documents/v2/cargo-snapshots",409)]
    [InlineData("GET","cargo-detail/",200)]
    [InlineData("PUT","cargo-detail/",409)]
    [InlineData("GET","commercial/comparison",200)]
    [InlineData("POST","commercial/comparison/review",403)]
    public async Task CargoAndCommercialRequestsPreserveVersionBodyAndOwnerStatus(string method,string path,int status)
    {
        const string prefix="/api/operations";
        var fullPath=prefix+"/cases/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/"+path;
        const string body="""{"expectedVersion":7,"lines":[]}""";
        using var handler=new CaptureHandler(status);
        using var client=new HttpClient(handler);
        var context=new DefaultHttpContext();
        context.Request.Method=method;
        context.Request.Path=fullPath;
        context.Request.QueryString=new QueryString("?costOnly=false");
        context.Request.Headers.Authorization="Bearer test-fixture";
        if (method!="GET")
        {
            var bytes=Encoding.UTF8.GetBytes(body);
            context.Request.Body=new MemoryStream(bytes);
            context.Request.ContentLength=bytes.Length;
            context.Request.ContentType="application/json";
        }
        context.Response.Body=new MemoryStream();
        var proxy=new GatewayProxyMiddleware(_=>throw new InvalidOperationException("Unrouted"),
            new Factory(client),Options.Create(new GatewayOptions { Routes=[new GatewayRoute {
                Prefix=prefix,Destination="http://operations-api:8080", StripPrefix=false }] }),
            NullLogger<GatewayProxyMiddleware>.Instance);
        await proxy.InvokeAsync(context);
        Assert.Equal(status,context.Response.StatusCode);
        Assert.Equal("http://operations-api:8080"+fullPath+"?costOnly=false",handler.Target);
        Assert.Equal(method,handler.Method);
        Assert.Equal("Bearer test-fixture",handler.Authorization);
        if (method!="GET") Assert.Equal(body,handler.Body);
    }
    [Fact]
    public async Task PublicGatewayRejectsInternalScheduleCredentialAndProxiesOperationalPatch()
    {
        const string path = "/api/operations/consolidation-itineraries/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/dates";
        using var handler = new CaptureHandler(200);
        using var client = new HttpClient(handler);
        var proxy = new GatewayProxyMiddleware(_ => throw new InvalidOperationException("Unrouted"),
            new Factory(client), Options.Create(new GatewayOptions { Routes = [new GatewayRoute {
                Prefix = "/api/operations", Destination = "http://operations-api:8080", StripPrefix = false }] }),
            NullLogger<GatewayProxyMiddleware>.Instance);
        var denied = new DefaultHttpContext();
        denied.Request.Path = path;
        denied.Request.Method = "PATCH";
        denied.Request.Headers["X-Dhole-Operations-Schedule-Key"] = "untrusted";
        await proxy.InvokeAsync(denied);
        Assert.Equal(403, denied.Response.StatusCode);
        Assert.Null(handler.Target);
        var allowed = new DefaultHttpContext();
        allowed.Request.Path = path;
        allowed.Request.Method = "PATCH";
        allowed.Request.Headers.Authorization = "Bearer test-fixture";
        allowed.Response.Body = new MemoryStream();
        await proxy.InvokeAsync(allowed);
        Assert.Equal(200, allowed.Response.StatusCode);
        Assert.Equal("http://operations-api:8080" + path, handler.Target);
    }
    private sealed class Factory(HttpClient client):IHttpClientFactory
    { public HttpClient CreateClient(string name)=>client; }
    private sealed class CaptureHandler(int status):HttpMessageHandler
    {
        public string? Target,Method,Authorization,Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Target=request.RequestUri?.AbsoluteUri;Method=request.Method.Method;
            Authorization=request.Headers.Authorization?.ToString();
            Body=request.Content is null?null:await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage((HttpStatusCode)status){Content=new StringContent("{}")};
        }
    }
}
