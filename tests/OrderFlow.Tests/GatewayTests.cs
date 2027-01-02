using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using OrderFlow.Gateway;
using Xunit;

namespace OrderFlow.Tests;

public sealed class GatewayTests
{
    private static WebApplication CreateGateway()
    {
        var app = GatewayHost.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            // Ignore the Order API host filter copied into the shared test output.
            builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1];scale-gateway";
            builder.Configuration["Tokens"] = "1";
            builder.Configuration["Orders"] = "3";
        });
        app.MapGet("/api/probe", () => "ok");
        return app;
    }

    [Fact]
    public async Task BudgetIsSharedAcrossRoutesButLocalToOneGateway()
    {
        await using var first = CreateGateway();
        await using var second = CreateGateway();
        await first.StartAsync();
        await second.StartAsync();
        using var a = first.GetTestClient();
        using var b = second.GetTestClient();
        Assert.Equal(200, (int)(await a.GetAsync("/health/live")).StatusCode);
        Assert.Equal(200, (int)(await a.GetAsync("/api/probe")).StatusCode);
        var denied = await a.GetAsync("/api/orders");
        Assert.Equal(429, (int)denied.StatusCode);
        Assert.True(denied.Headers.RetryAfter?.Delta >= TimeSpan.FromSeconds(1));
        Assert.Equal(200, (int)(await b.GetAsync("/api/probe")).StatusCode);
    }

    [Fact]
    public async Task PublicClientsCannotSelectTheInternalListenerWithHost()
    {
        await using var app = CreateGateway();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Host = "scale-gateway:8081";
        Assert.Equal(404, (int)(await client.GetAsync("/internal/payments/1")).StatusCode);
        client.DefaultRequestHeaders.Host = "untrusted.invalid";
        Assert.Equal(400, (int)(await client.GetAsync("/api/probe")).StatusCode);
    }
}
