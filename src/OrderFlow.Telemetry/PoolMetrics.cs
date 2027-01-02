using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using Microsoft.Extensions.Hosting;

namespace OrderFlow.Telemetry;

// Only enabled for the scaling lab. No connection strings or SQL statements are captured.
internal sealed class PoolMetrics : EventListener, IHostedService
{
    internal static readonly Histogram<double> Query = Signals.Meter.CreateHistogram<double>("orderflow_sql_ms");

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft.Data.SqlClient.EventSource")
            EnableEvents(source, EventLevel.Informational, EventKeywords.None,
                new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "2" });
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName != "EventCounters" || e.Payload?[0] is not IDictionary<string, object> data ||
            !data.TryGetValue("Name", out var name) || !data.TryGetValue("Mean", out var value) ||
            name is not ("number-of-active-connections" or "number-of-free-connections" or "number-of-pooled-connections"))
            return;
        Signals.State((string)name, Convert.ToDouble(value));
    }

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) { Dispose(); return Task.CompletedTask; }
}
