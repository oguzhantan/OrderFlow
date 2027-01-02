using OrderFlow.Telemetry;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using OrderFlow.Application;
using StackExchange.Redis;

namespace OrderFlow.Infrastructure;

internal sealed class DisabledCache : IProductCache
{
    public Task<ProductSnapshot?> GetAsync(int id, Func<CancellationToken, Task<ProductSnapshot?>> load,
        CancellationToken ct) => load(ct);

    public Task InvalidateAsync(int id) => Task.CompletedTask;
}

internal sealed class ProductCache(TimeSpan ttl, string prefix, ILogger<ProductCache> log,
    IConnectionMultiplexer? redis) : IProductCache, IDisposable
{
    private readonly MemoryCache? memory = redis is null ? new(new MemoryCacheOptions { SizeLimit = 4096 }) : null;
    // A fixed number of stripes bounds lock storage even for arbitrary missing IDs.
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();
    private long bypassUntil;

    private SemaphoreSlim Gate(int id) => gates[id & 255];

    public async Task<ProductSnapshot?> GetAsync(int id, Func<CancellationToken, Task<ProductSnapshot?>> load,
        CancellationToken ct)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref bypassUntil))
            return await load(ct);

        var gate = Gate(id);
        await gate.WaitAsync(ct);
        try
        {
            ProductSnapshot? hit;
            RedisValue previous = RedisValue.Null;
            if (memory is not null)
                hit = memory.Get<ProductSnapshot>(id);
            else
            {
                try
                {
                    using var read = Signals.Spans.StartActivity("redis.get");
                    previous = await redis!.GetDatabase().StringGetAsync(prefix + id).WaitAsync(ct);
                    hit = Decode(previous, id);
                }
                catch (Exception ex) when (IsUnavailable(ex))
                {
                    Signals.Count("cache_fallback");
                    log.LogWarning("Redis read unavailable for {Id}. Using SQL.", id);
                    return await load(ct);
                }
            }

            if (hit is not null)
            {
                log.LogDebug("Product cache hit {Id}", id);
                Signals.Count("cache_hit");
                return hit;
            }

            Signals.Count("cache_miss");
            log.LogDebug("Product cache miss {Id}", id);
            var value = await load(ct);
            if (value is null) return null;

            if (memory is not null)
                memory.Set(id, value, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(ttl));
            else
            {
                try
                {
                    // A concurrent commit replaces the observed value with a fresh marker.
                    // Only publish if the key is still exactly as it was before the SQL read.
                    using var fill = Signals.Spans.StartActivity("redis.fill");
                    var transaction = redis!.GetDatabase().CreateTransaction();
                    RedisKey key = prefix + id;
                    transaction.AddCondition(previous.IsNull ? Condition.KeyNotExists(key) : Condition.StringEqual(key, previous));
                    var write = transaction.StringSetAsync(key, JsonSerializer.Serialize(value), ttl);
                    if (await transaction.ExecuteAsync()) await write;
                }
                catch (Exception ex) when (IsUnavailable(ex))
                {
                    log.LogWarning("Redis fill unavailable for {Id}. Returning SQL result.", id);
                }
            }
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    private static ProductSnapshot? Decode(RedisValue raw, int id)
    {
        if (raw.IsNullOrEmpty || raw.ToString().StartsWith('!')) return null;
        try
        {
            var value = JsonSerializer.Deserialize<ProductSnapshot>(raw.ToString());
            return value?.Id == id && value.Version is { Length: 12 } &&
                Convert.TryFromBase64String(value.Version, stackalloc byte[8], out var length) && length == 8
                ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public async Task InvalidateAsync(int id)
    {
        if (memory is not null)
        {
            var gate = Gate(id);
            await gate.WaitAsync();
            try { memory.Remove(id); }
            finally { gate.Release(); }
            return;
        }

        try
        {
            using var invalidate = Signals.Spans.StartActivity("redis.invalidate");
            await redis!.GetDatabase().StringSetAsync(prefix + id, "!" + Guid.NewGuid().ToString("N"), ttl);
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            // Skip potentially stale values on this instance while the old keys expire.
            Interlocked.Exchange(ref bypassUntil, Environment.TickCount64 + (long)ttl.TotalMilliseconds);
            log.LogWarning("Redis invalidation failed for {Id}. Bypassing cache for one TTL.", id);
        }
    }

    private static bool IsUnavailable(Exception ex) => ex is RedisException or TimeoutException;

    public void Dispose()
    {
        memory?.Dispose();
        foreach (var gate in gates) gate.Dispose();
    }
}
