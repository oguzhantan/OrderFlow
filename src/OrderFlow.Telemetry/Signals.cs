using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace OrderFlow.Telemetry;

public static class Signals
{
    internal const string Source = "OrderFlow";
    public static readonly ActivitySource Spans = new(Source);
    internal static readonly Meter Meter = new(Source);
    private static readonly Counter<long> Operations = Meter.CreateCounter<long>("orderflow_operations");
    public static readonly Gauge<double> Values = Meter.CreateGauge<double>("orderflow_state");
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("orderflow_http_seconds");
    public static void Count(string operation) => Operations.Add(1, new KeyValuePair<string, object?>("operation", operation));
    public static void State(string name, double value) => Values.Record(value, new KeyValuePair<string, object?>("state", name));

    public static string MessageId(string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..24];

    public static Activity? Resume(string name, ActivityKind kind, string? parent, string? state)
    {
        ActivityContext.TryParse(parent, state, true, out var context);
        return Spans.StartActivity(name, kind, context);
    }

    public static void Identify(int orderId, string? messageId = null, Guid? eventId = null)
    {
        var span = Activity.Current;
        span?.SetTag("order.id", orderId);
        if (messageId != null) span?.SetTag("message.id", MessageId(messageId));
        if (eventId != null) span?.SetTag("event.id", eventId.Value.ToString());
    }
}

internal sealed class TraceFields : ILogEventEnricher
{
    public void Enrich(LogEvent entry, ILogEventPropertyFactory factory)
    {
        if (Activity.Current is not { } span) return;
        void Add(string name, object? value)
        {
            if (value != null) entry.AddPropertyIfAbsent(factory.CreateProperty(name, value));
        }
        Add("CorrelationId", span.TraceId.ToString());
        Add("TraceId", span.TraceId.ToString());
        Add("SpanId", span.SpanId.ToString());
        Add("OrderId", span.GetTagItem("order.id"));
        Add("MessageId", span.GetTagItem("message.id"));
        Add("EventId", span.GetTagItem("event.id"));
    }
}
