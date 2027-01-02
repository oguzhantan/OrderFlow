using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Transforms;

namespace OrderFlow.Gateway;

public static class GatewayHost
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var config = builder.Configuration;
        var policy = config["Balance"] ?? "RoundRobin";
        if (policy is not ("RoundRobin" or "LeastRequests")) throw new InvalidOperationException("Invalid policy.");
        int limit = config.GetValue("Tokens", 0);
        if (limit < 0) throw new InvalidOperationException("Invalid token budget.");

        ClusterConfig Cluster(string name, string prefix)
        {
            int count = config.GetValue(name, 1);
            if (count is < 1 or > 3) throw new InvalidOperationException("Expected one to three replicas.");
            return new ClusterConfig
            {
                ClusterId = name, LoadBalancingPolicy = policy,
                Destinations = Enumerable.Range(1, count).ToDictionary(i => prefix + i,
                    i => new DestinationConfig { Address = $"http://{prefix}{i}:8080/" }),
                HealthCheck = new HealthCheckConfig
                {
                    AvailableDestinationsPolicy = "HealthyAndUnknown",
                    Active = new ActiveHealthCheckConfig
                    {
                        Enabled = true, Policy = "ConsecutiveFailures", Path = "/health/ready",
                        Interval = TimeSpan.FromSeconds(2), Timeout = TimeSpan.FromSeconds(1)
                    },
                    Passive = new PassiveHealthCheckConfig
                    {
                        Enabled = true, Policy = "TransportFailureRate", ReactivationPeriod = TimeSpan.FromSeconds(5)
                    }
                }
            };
        }

        builder.Services.Configure<ConsecutiveFailuresHealthPolicyOptions>(o => o.DefaultThreshold = 2);
        builder.Services.Configure<TransportFailureRateHealthPolicyOptions>(o =>
        {
            o.MinimalTotalCountThreshold = 3;
            o.DetectionWindowSize = TimeSpan.FromSeconds(5);
            o.DefaultFailureRateLimit = 0.5;
        });
        builder.Services.AddReverseProxy().LoadFromMemory(
        [
            new RouteConfig { RouteId = "public", ClusterId = "Orders", Match = new() { Path = "/api/{**rest}" } },
            new RouteConfig { RouteId = "private", ClusterId = "Payments", Match = new() { Path = "/internal/payments/{**rest}" } }
        ], [Cluster("Orders", "s11-o"), Cluster("Payments", "s11-p")])
        .AddTransforms(t => t.AddResponseTransform(ctx =>
        {
            var request = ctx.HttpContext.Request;
            if (ctx.ProxyResponse?.Headers.Location is { IsAbsoluteUri: true } location)
                ctx.HttpContext.Response.Headers.Location = $"{request.Scheme}://{request.Host}{location.PathAndQuery}";
            if (config.GetValue<bool>("ShowReplica"))
                ctx.HttpContext.Response.Headers["X-Replica"] = ctx.HttpContext.GetReverseProxyFeature().ProxiedDestination?.DestinationId;
            return ValueTask.CompletedTask;
        }));

        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                limit == 0 || !ctx.Request.Path.StartsWithSegments("/api")
                    ? RateLimitPartition.GetNoLimiter("excluded")
                    : RateLimitPartition.GetTokenBucketLimiter("gateway", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = limit, TokensPerPeriod = limit, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        AutoReplenishment = true, QueueLimit = 0
                    }));
            o.OnRejected = (rejected, _) =>
            {
                var seconds = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var delay)
                    ? Math.Max(1, Math.Ceiling(delay.TotalSeconds)) : 1;
                rejected.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };
        });
        var app = builder.Build();
        app.UseRouting();
        app.Use(async (ctx, next) =>
        {
            // Trust only the local socket. The Host header and forwarded headers are client controlled.
            if (ctx.Request.Host.Host.ToLowerInvariant() is not ("localhost" or "127.0.0.1" or "[::1]" or "scale-gateway"))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            bool internalPort = ctx.Connection.LocalPort == 8081;
            if (ctx.Request.Path != "/health/live" && !ctx.Request.Path.StartsWithSegments(internalPort ? "/internal" : "/api"))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            await next();
        });
        app.UseRateLimiter();
        app.MapGet("/health/live", () => Results.Ok());
        app.MapReverseProxy();
        return app;
    }
}
