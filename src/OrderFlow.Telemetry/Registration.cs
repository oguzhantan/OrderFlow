using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Formatting.Json;

namespace OrderFlow.Telemetry;

public static class TelemetryRegistration
{
    public static void Observe(this IHostApplicationBuilder builder, string service)
    {
        var config = builder.Configuration;
        if (config["LabReplica"] is { Length: > 0 } replica)
        {
            service = replica;
            builder.Services.AddHostedService<PoolMetrics>();
        }
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog((_, logger) =>
        {
            logger.MinimumLevel.Information()
                .Filter.ByIncludingOnly(e => e.Properties.TryGetValue("SourceContext", out var source)
                    && source.ToString().Trim('"').StartsWith("OrderFlow.", StringComparison.Ordinal))
                .Enrich.WithProperty("ServiceName", service)
                .Enrich.WithProperty("Environment", builder.Environment.EnvironmentName)
                .Enrich.With<TraceFields>()
                .WriteTo.Console(new JsonFormatter());
            if (config["Telemetry:Seq"] is { Length: > 0 } seq)
                logger.WriteTo.Seq(seq, queueSizeLimit: 2000);
        }, preserveStaticLogger: true);

        if (config["Telemetry:Endpoint"] is not { Length: > 0 } traces ||
            config["Telemetry:Metrics"] is not { Length: > 0 } metrics) return;

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(service))
            .WithTracing(t => t.AddSource(Signals.Source)
                .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation()
                .AddSqlClientInstrumentation(o => o.Filter = _ => Activity.Current?.Parent != null)
                .AddProcessor(new SafeTags())
                .AddOtlpExporter(o =>
                {
                    o.Protocol = OtlpExportProtocol.HttpProtobuf;
                    o.Endpoint = new Uri(traces);
                    o.TimeoutMilliseconds = 2000;
                }))
            .WithMetrics(m => m.AddMeter(Signals.Source, "System.Runtime")
                .AddView("orderflow_http_seconds", new ExplicitBucketHistogramConfiguration
                {
                    Boundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10]
                })
                .AddOtlpExporter((o, reader) =>
                {
                    o.Protocol = OtlpExportProtocol.HttpProtobuf;
                    o.Endpoint = new Uri(metrics);
                    o.TimeoutMilliseconds = 2000;
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 5000;
                }));
        builder.Services.AddHostedService<Heartbeat>();
    }

    public static void MeasureRequests(this WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/health")) { await next(); return; }
            var started = Stopwatch.GetTimestamp();
            var status = 500;
            try
            {
                await next();
                status = ctx.Response.StatusCode;
            }
            finally
            {
                Signals.Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
                    new KeyValuePair<string, object?>("status", status / 100 + "xx"));
            }
        });
    }

    private sealed class SafeTags : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity span)
        {
            if (span.Source.Name.Contains("SqlClient", StringComparison.OrdinalIgnoreCase))
                PoolMetrics.Query.Record(span.Duration.TotalMilliseconds);
            foreach (var key in new[] { "db.statement", "db.query.text", "url.query", "url.full", "http.url", "db.connection_string" })
                span.SetTag(key, null);
            if (span.StatusDescription != null) span.SetStatus(span.Status);
        }
    }

    private sealed class Heartbeat : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                Signals.State("heartbeat", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                await Task.Delay(3000, ct);
            }
        }
    }
}
