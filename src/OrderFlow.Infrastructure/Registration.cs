using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Application;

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
        return services;
    }
}
