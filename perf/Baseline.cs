#:property PublishAot=false
using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;

using var client = new HttpClient { BaseAddress = new("http://127.0.0.1:5276/api/") };
var ids = new List<int>();
for (int i = 0; i < 20; i++)
{
    using var response = await client.PostAsJsonAsync("products", new
    {
        name = $"Baseline {i}", price = 10 + i, stockQuantity = 1000, isActive = true
    });
    response.EnsureSuccessStatusCode();
    ids.Add((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32());
}

Console.WriteLine($"{DateTime.UtcNow:u} | {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} | {Environment.ProcessorCount} logical CPUs");
Console.WriteLine("20 products, 2 closed-loop clients, 40 warm-up and 400 measured requests per workload");
Console.WriteLine("| Workload | Mean ms | P50 | P95 | P99 | req/s | Error % |");
Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|");
foreach (bool write in new[] { false, true })
{
    await Run(write, 40);
    await Run(write, 400);
}

async Task Run(bool write, int count)
{
    var times = new double[count];
    int errors = 0;
    var clock = Stopwatch.StartNew();
    await Task.WhenAll(Worker(0), Worker(1));
    clock.Stop();
    if (count == 40)
    {
        if (errors > 0) throw new Exception("Warm-up failed.");
        return;
    }
    Array.Sort(times);
    double P(int percentile) => times[count * percentile / 100 - 1];
    Console.WriteLine(FormattableString.Invariant(
        $"| {(write ? "POST orders" : "GET product by ID")} | {times.Average():F3} | {P(50):F3} | {P(95):F3} | {P(99):F3} | {count / clock.Elapsed.TotalSeconds:F2} | {100d * errors / count:F2} |"));

    async Task Worker(int offset)
    {
        for (int i = offset; i < count; i += 2)
        {
            int productId = ids[i % ids.Count];
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var response = write
                    ? await client.PostAsJsonAsync("orders", new { items = new[] { new { productId, quantity = 1 } } })
                    : await client.GetAsync($"products/{productId}");
                if ((int)response.StatusCode != (write ? 201 : 200)) Interlocked.Increment(ref errors);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Interlocked.Increment(ref errors);
            }
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }
}
