using OrderFlow.Telemetry;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OrderFlow.Streaming;

namespace OrderFlow.Messaging;

public sealed class InboxEntry
{
    public required string MessageId { get; init; }
    public DateTime ProcessedAt { get; init; } = DateTime.UtcNow;
}

public sealed class OutboxEntry
{
    public DateTime EnqueuedAt { get; init; }
    public string? TraceParent { get; init; } = System.Diagnostics.Activity.Current?.Id;
    public string? TraceState { get; init; } = System.Diagnostics.Activity.Current?.TraceStateString;
    public long Id { get; init; }
    public required string Destination { get; init; }
    public required string MessageId { get; init; }
    public required string Route { get; init; }
    public required string Body { get; init; }
    public int OrderId { get; init; }
    public DateTime Due { get; set; }
    public Guid? Lease { get; set; }
    public int Attempts { get; set; }
    public DateTime? PublishedAt { get; set; }

    public static void Configure(ModelBuilder model)
    {
        var inbox = model.Entity<InboxEntry>().ToTable("Inbox");
        inbox.HasKey(x => x.MessageId);
        inbox.Property(x => x.MessageId).HasMaxLength(100);
        var box = model.Entity<OutboxEntry>().ToTable("Outbox");
        box.Property(x => x.EnqueuedAt).HasDefaultValueSql("SYSUTCDATETIME()");
        box.Property(x => x.TraceParent).HasMaxLength(128);
        box.Property(x => x.Destination).HasMaxLength(260);
        box.Property(x => x.Route).HasMaxLength(60);
        box.Property(x => x.MessageId).HasMaxLength(100);
        box.HasIndex(x => x.MessageId).IsUnique();
        box.HasIndex(x => new { x.Destination, x.OrderId, x.Id }).HasFilter("[PublishedAt] IS NULL");
        box.HasIndex(x => new { x.Destination, x.Due }).HasFilter("[PublishedAt] IS NULL");
    }

    internal PaymentMessage Decode() => Routing.Decode(Route, Encoding.UTF8.GetBytes(Body));
}

public sealed class Delivery(IConfiguration config, Topology topology)
{
    public string Rabbit => "rabbit/" + topology.Exchange;
    public string Kafka => "kafka/" + (config["Kafka:Topic"] ?? BusinessEvent.Topic);

    public void Enqueue(DbContext db, PaymentMessage message) => db.Add(new OutboxEntry
    {
        Destination = Rabbit, OrderId = message.OrderId, MessageId = message.MessageId,
        Route = Routing.Key(message), Body = JsonSerializer.Serialize(message, message.GetType())
    });

    public void Enqueue(DbContext db, BusinessEvent data) => db.Add(new OutboxEntry
    {
        Destination = Kafka, OrderId = data.OrderId, MessageId = data.EventId.ToString("N"),
        Route = data.EventType, Body = JsonSerializer.Serialize(data)
    });
}
