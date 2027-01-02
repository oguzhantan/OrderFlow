using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Application;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using OrderFlow.Streaming;

namespace OrderFlow.Infrastructure;

public static class Registration
{
    public static IServiceCollection AddPaymentsClient(this IServiceCollection services, IConfiguration config)
    {
        services.AddHttpClient<IPaymentClient, PaymentClient>(client =>
        {
            var url = new Uri(config["Payments:Url"] ?? "http://127.0.0.1:5288/");
            if (url.Scheme != "http" || (!url.IsLoopback && url.Host != "payments" && !(url.Host == "scale-gateway" && url.Port == 8081)))
                throw new InvalidOperationException("Unsupported internal payment endpoint.");
            client.BaseAddress = url;
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("X-OrderFlow-Key", config["Payments:Token"]
                ?? throw new InvalidOperationException("Configure Payments__Token."));
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, PooledConnectionLifetime = TimeSpan.FromSeconds(30)
        })
        .AddResilienceHandler("payments", pipeline => pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
        {
            MinimumThroughput = 8, FailureRatio = 0.75, SamplingDuration = TimeSpan.FromSeconds(30),
            BreakDuration = TimeSpan.FromSeconds(5)
        }));
        return services;
    }

    public static IServiceCollection AddOrderFlowSql(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<OrderFlowDb>(options =>
            options.UseSqlServer(configuration.GetConnectionString("Orders")
                ?? throw new InvalidOperationException("Configure ConnectionStrings__Orders.")));
        services.AddScoped<IProductStore, ProductStore>();
        services.AddScoped<IOrderStore, OrderStore>();
        services.AddSingleton<EventPublisher>();
        var mode = configuration["ProductCache:Mode"] ?? "Off";
        if (mode == "Off") return services.AddSingleton<IProductCache, DisabledCache>();
        if (mode is not ("Memory" or "Redis"))
            throw new InvalidOperationException("ProductCache mode must be Off, Memory or Redis.");
        if (!int.TryParse(configuration["ProductCache:TtlSeconds"] ?? "60", out int seconds) || seconds is < 1 or > 3600)
            throw new InvalidOperationException("ProductCache TTL must be between 1 and 3600 seconds.");

        if (mode == "Redis")
        {
            services.AddSingleton<IConnectionMultiplexer>(_ =>
            {
                var options = ConfigurationOptions.Parse(configuration.GetConnectionString("Redis") ?? "127.0.0.1:16379");
                options.AbortOnConnectFail = false;
                options.ConnectRetry = 1;
                options.ConnectTimeout = 500;
                options.AsyncTimeout = 500;
                options.BacklogPolicy = BacklogPolicy.FailFast;
                return ConnectionMultiplexer.Connect(options);
            });
        }
        services.AddSingleton<IProductCache>(sp =>
        {
            var sql = new SqlConnectionStringBuilder(configuration.GetConnectionString("Orders"));
            var server = configuration["ProductCache:ServerIdentity"] ?? sql.DataSource;
            return new ProductCache(TimeSpan.FromSeconds(seconds), $"orderflow:v1:{server}:{sql.InitialCatalog}:product:",
                sp.GetRequiredService<ILogger<ProductCache>>(), mode == "Redis" ? sp.GetRequiredService<IConnectionMultiplexer>() : null);
        });
        return services;
    }
}
