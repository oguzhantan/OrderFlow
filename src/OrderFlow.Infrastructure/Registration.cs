using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Application;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace OrderFlow.Infrastructure;

public static class Registration
{
    public static IServiceCollection AddOrderFlowSql(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<OrderFlowDb>(options =>
            options.UseSqlServer(configuration.GetConnectionString("OrderFlow")
                ?? throw new InvalidOperationException("Configure ConnectionStrings__OrderFlow.")));
        services.AddScoped<IProductStore, ProductStore>();
        services.AddScoped<IOrderStore, OrderStore>();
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
            var sql = new SqlConnectionStringBuilder(configuration.GetConnectionString("OrderFlow"));
            return new ProductCache(TimeSpan.FromSeconds(seconds), $"orderflow:v1:{sql.DataSource}:{sql.InitialCatalog}:product:",
                sp.GetRequiredService<ILogger<ProductCache>>(), mode == "Redis" ? sp.GetRequiredService<IConnectionMultiplexer>() : null);
        });
        return services;
    }
}
