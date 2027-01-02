using OrderFlow.Telemetry;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Application;
using OrderFlow.Infrastructure;

namespace OrderFlow.Api;

public sealed class ReconciliationWorker(IServiceScopeFactory scopes, ILogger<ReconciliationWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<OrderFlowDb>();
                var due = db.Orders.Where(x => x.PendingPaymentKey != null &&
                    (x.ReconcileAt == null || x.ReconcileAt <= DateTime.UtcNow));
                var next = await due.OrderBy(x => x.ReconcileAt).ThenBy(x => x.Id)
                    .Select(x => new { x.Id, x.PendingPaymentKey }).FirstOrDefaultAsync(ct);
                if (next != null)
                {
                    // Lease the exact attempt. Never reserve another charge from a stale scan.
                    var claimed = await due.Where(x => x.Id == next.Id && x.PendingPaymentKey == next.PendingPaymentKey)
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReconcileAt,
                            x => DateTime.UtcNow.AddSeconds(60)), ct);
                    if (claimed == 0) continue;
                    using var span = Signals.Spans.StartActivity("saga.reconcile");
                    Signals.Identify(next.Id);
                    Signals.Count("reconciliation");
                    log.LogInformation("Reconciling order {OrderId}", next.Id);
                    var order = await db.Orders.Include(x => x.Items)
                        .SingleOrDefaultAsync(x => x.Id == next.Id && x.PendingPaymentKey == next.PendingPaymentKey, ct);
                    if (order != null)
                        await services.GetRequiredService<PaymentService>().CompleteAsync(order, ct);
                    continue;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Reconciliation interrupted. Pending attempts remain eligible for retry.");
            }
            await Task.Delay(1500, ct);
        }
    }
}
