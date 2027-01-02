using OrderFlow.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace OrderFlow.Analytics;

public static class WorkerHost
{
    public static Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Observe("analytics");
        builder.Services.AddHostedService<AnalyticsWorker>();
        return builder.Build().RunAsync();
    }
}
