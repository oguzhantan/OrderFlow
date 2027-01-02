using Microsoft.EntityFrameworkCore;
using OrderFlow.Domain;
using OrderFlow.Infrastructure;
using OrderFlow.Telemetry;

namespace OrderFlow.Api;

internal sealed class SagaMetrics(IServiceScopeFactory scopes, ILogger<SagaMetrics> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderFlowDb>();
                var counts = await db.Orders.GroupBy(o => o.Status == OrderStatus.Paid ? "paid" :
                    o.Status == OrderStatus.Cancelled ? "cancelled" : o.PendingPaymentKey != null ? "pending" :
                    o.LastDeclinedKey != null ? "declined" : "reserved")
                    .Select(g => new { State = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.State, x => x.Count, ct);
                foreach (var state in new[] { "reserved", "pending", "paid", "cancelled", "declined" })
                    Signals.State("saga_" + state, counts.GetValueOrDefault(state));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { log.LogWarning("Saga sample unavailable"); }
            await Task.Delay(10000, ct);
        }
    }
}
