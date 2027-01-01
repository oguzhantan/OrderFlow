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
            SessionTimeoutMs = 10000
        }).SetErrorHandler((_, error) => log.LogWarning("Kafka consumer: {Code}", error.Code)).Build();

        consumer.Subscribe(topic);
        log.LogInformation("Subscribed to {Topic} as {Group}. Restored {Count} events", topic, group, totals.Count);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var record = consumer.Consume(stoppingToken);
                var data = JsonSerializer.Deserialize<BusinessEvent>(record.Message.Value)
                    ?? throw new InvalidDataException("Missing event");
                if (record.Message.Key != BusinessEvent.Key(data.OrderId))
                    throw new InvalidDataException("Unexpected Kafka message key.");

                var added = totals.Apply(data);
                // If we stop after the file rename, replay sees the ID and commits without counting twice.
                consumer.Commit(record);
                log.LogInformation("{Position} {Type} {Id} new={Added} count={Count} approvedTotal={Total}",
                    record.TopicPartitionOffset, data.EventType, data.EventId, added,
                    totals.CountFor(data.EventType), totals.ApprovedTotal);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { consumer.Close(); }
    }
}
