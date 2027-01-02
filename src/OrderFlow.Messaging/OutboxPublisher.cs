using OrderFlow.Telemetry;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrderFlow.Streaming;

namespace OrderFlow.Messaging;

public sealed class OutboxPublisher<T>(IServiceScopeFactory scopes, Delivery delivery,
    PaymentBus rabbit, EventPublisher kafka, IConfiguration config, ILogger<OutboxPublisher<T>> log)
    : BackgroundService where T : DbContext
{
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        Pump(delivery.Rabbit, ct), Pump(delivery.Kafka, ct));

    private async Task Pump(string destination, CancellationToken ct)
    {
        if (destination == delivery.Kafka && string.IsNullOrWhiteSpace(config["Kafka:BootstrapServers"])) return;
        if (destination == delivery.Rabbit && config["Rabbit:Enabled"] == "false") return;
        var idleMs = Math.Clamp(config.GetValue("Outbox:IdleMs", 300), 50, 5000);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (destination != delivery.Rabbit || rabbit.Ready)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<T>();
                    var entry = await ClaimAsync(db, destination, ct);
                    if (entry != null)
                    {
                        await DispatchAsync(db, entry, ct);
                        continue;
                    }
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Outbox polling failed for {Destination}", destination);
                await Task.Delay(2000, ct);
            }
            await Task.Delay(idleMs, ct);
        }
    }

    // Atomic claim using SQL time. Never hold a transaction over a broker call.
    public static async Task<OutboxEntry?> ClaimAsync(T db, string destination, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            ;WITH nextRow AS (
                SELECT TOP (1) o.* FROM dbo.Outbox o WITH (UPDLOCK, ROWLOCK)
                WHERE o.Destination = {destination} AND o.PublishedAt IS NULL AND o.Due <= SYSUTCDATETIME()
                  AND NOT EXISTS (SELECT 1 FROM dbo.Outbox p
                      WHERE p.Destination = o.Destination AND p.OrderId = o.OrderId
                        AND p.Id < o.Id AND p.PublishedAt IS NULL)
                ORDER BY o.Due, o.Id
            )
            UPDATE nextRow SET Lease = {token}, Due = DATEADD(second, 30, SYSUTCDATETIME()),
                Attempts = Attempts + 1
            """, ct);
        return changed == 0 ? null : await db.Set<OutboxEntry>().AsNoTracking()
            .SingleAsync(o => o.Lease == token, ct);
    }

    private async Task DispatchAsync(T db, OutboxEntry row, CancellationToken ct)
    {
        using var span = Signals.Resume("outbox.dispatch", System.Diagnostics.ActivityKind.Internal, row.TraceParent, row.TraceState);
        Signals.Identify(row.OrderId, row.MessageId, Guid.TryParse(row.MessageId, out var id) ? id : null);
        var owned = db.Set<OutboxEntry>().Where(o => o.Id == row.Id && o.Lease == row.Lease);
        try
        {
            if (row.Destination == delivery.Kafka)
                await kafka.PublishAsync(JsonSerializer.Deserialize<BusinessEvent>(row.Body)!, ct);
            else
                await rabbit.PublishAsync(row.Decode(), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            Signals.Count("outbox_retry");
            log.LogWarning("Unconfirmed delivery {MessageId}, attempt {Attempts}", Signals.MessageId(row.MessageId), row.Attempts);
            int delay = 1 << Math.Min(row.Attempts, 6);
            await owned.ExecuteUpdateAsync(set => set.SetProperty(o => o.Lease, (Guid?)null)
                .SetProperty(o => o.Due, o => DateTime.UtcNow.AddSeconds(delay)), ct);
            return;
        }
        log.LogInformation("Published {Route} for order {OrderId}", row.Route, row.OrderId);
        await owned.ExecuteUpdateAsync(set => set.SetProperty(o => o.Lease, (Guid?)null)
            .SetProperty(o => o.PublishedAt, o => DateTime.UtcNow), ct);
    }
}
