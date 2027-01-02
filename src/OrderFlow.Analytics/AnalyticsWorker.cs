using OrderFlow.Telemetry;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrderFlow.Streaming;

namespace OrderFlow.Analytics;

public sealed class AnalyticsWorker(IConfiguration config, ILogger<AnalyticsWorker> log) : BackgroundService
{
    public const string DefaultGroup = "orderflow.analytics.v1";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Consume(stoppingToken); }
            catch (KafkaException error) when (!error.Error.IsFatal)
            {
                log.LogWarning("Resuming from committed Kafka offsets after {Error}", error.Error.Code);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private void Consume(CancellationToken stoppingToken)
    {
        var topic = config["Kafka:Topic"] ?? BusinessEvent.Topic;
        var group = config["Analytics:GroupId"] ?? DefaultGroup;
        var directory = config["Analytics:Directory"] ?? ".analytics";
        var totals = new EventTotals(directory);
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = config["Kafka:BootstrapServers"] ?? "127.0.0.1:19092",
            GroupId = group,
            AllowAutoCreateTopics = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.Range,
            StatisticsIntervalMs = 5000,
            SessionTimeoutMs = 10000
        }).SetStatisticsHandler((_, json) =>
        {
            using var stats = JsonDocument.Parse(json);
            if (!stats.RootElement.GetProperty("topics").TryGetProperty(topic, out var stream)) return;
            long lag = 0;
            foreach (var partition in stream.GetProperty("partitions").EnumerateObject())
                if (partition.Value.TryGetProperty("consumer_lag", out var value))
                    lag += Math.Max(0, value.GetInt64());
            Signals.State("consumer_lag", lag);
        }).SetErrorHandler((_, error) => log.LogWarning("Kafka consumer: {Code}", error.Code)).Build();

        consumer.Subscribe(topic);
        log.LogInformation("Subscribed to {Topic} as {Group}. Restored {Count} events", topic, group, totals.Count);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var record = consumer.Consume(stoppingToken);
                string? Header(string name) => record.Message.Headers?.TryGetLastBytes(name, out var value) == true && value != null
                    ? Encoding.UTF8.GetString(value) : null;
                using var span = Signals.Resume("kafka.process", ActivityKind.Consumer, Header("traceparent"), Header("tracestate"));
                var data = JsonSerializer.Deserialize<BusinessEvent>(record.Message.Value)
                    ?? throw new InvalidDataException("Missing event");
                if (record.Message.Key != BusinessEvent.Key(data.OrderId))
                    throw new InvalidDataException("Unexpected Kafka message key.");

                Signals.Identify(data.OrderId, eventId: data.EventId);
                var added = totals.Apply(data);
                // If we stop after the file rename, replay sees the ID and commits without counting twice.
                consumer.Commit(record);
                Signals.Count(added ? "kafka_consume" : "kafka_duplicate");
                log.LogInformation("{Position} {Type} {Id} new={Added} count={Count} approvedTotal={Total}",
                    record.TopicPartitionOffset, data.EventType, data.EventId, added,
                    totals.CountFor(data.EventType), totals.ApprovedTotal);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { consumer.Close(); }
    }
}
