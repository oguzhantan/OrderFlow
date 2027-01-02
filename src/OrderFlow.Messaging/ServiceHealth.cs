using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrderFlow.Telemetry;

namespace OrderFlow.Messaging;

public static class ServiceHealth
{
    public static async Task<int> ProbeAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try { return (await client.GetAsync("http://127.0.0.1:8080/health/ready")).IsSuccessStatusCode ? 0 : 1; }
        catch (Exception) { return 1; }
    }

    public static void MapProbes<T>(this WebApplication app) where T : DbContext
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", async (HttpContext context, CancellationToken ct) =>
        {
            var db = context.RequestServices.GetRequiredService<T>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await db.Set<OutboxEntry>().AnyAsync(timeout.Token);
                return Results.Ok(new { status = "ready" });
            }
            catch (Exception) { return Results.StatusCode(503); }
        });
    }
}

public sealed class Backlog<T>(IServiceScopeFactory scopes, ILogger<Backlog<T>> log) : BackgroundService where T : DbContext
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<T>();
                var row = await db.Set<OutboxEntry>().Where(x => x.PublishedAt == null)
                    .GroupBy(x => 1).Select(g => new { Count = g.Count(), First = g.Min(x => x.EnqueuedAt) })
                    .SingleOrDefaultAsync(ct);
                Signals.State("outbox", row?.Count ?? 0);
                Signals.State("oldest_seconds", row == null ? 0 : Math.Max(0, (DateTime.UtcNow - row.First).TotalSeconds));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { log.LogWarning("Outbox sample unavailable"); }
            await Task.Delay(5000, ct);
        }
    }
}
