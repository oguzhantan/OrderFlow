using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api;
using OrderFlow.Domain;

namespace OrderFlow.Tests;

public sealed partial class MessagingTests
{
    // Opt-in live checks run in separate processes to keep SDK providers and resource labels isolated.
    [Fact]
    public async Task TraceJourney()
    {
        await using var stream = new TestStream();
        await stream.CreateAsync();
        await using var orders = sql.Open();
        await using var payments = sql.OpenPayments();
        bool observe = Environment.GetEnvironmentVariable("ORDERFLOW_LIVE_TELEMETRY") == "1";
        var trace = ActivityTraceId.CreateRandom().ToString();
        var processes = new List<Process>();
        var directory = Path.Combine(AppContext.BaseDirectory, ".analytics", stream.Topic);

        static string Address()
        {
            using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            return $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/";
        }

        var paymentUrl = Address();
        var orderUrl = Address();
        Process Launch(string app, string? url = null)
        {
            var start = new ProcessStartInfo("dotnet", $"OrderFlow.{app}.dll")
            {
                WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true
            };
            var env = start.Environment;
            env.Remove("ConnectionStrings__Payments");
            env.Remove("ConnectionStrings__Orders");
            env.Remove("Payments__Token");
            if (app == "Api") env["ConnectionStrings__Orders"] = orders.Database.GetConnectionString();
            if (app == "Payments") env["ConnectionStrings__Payments"] = payments.Database.GetConnectionString();
            if (url != null)
            {
                env["ASPNETCORE_URLS"] = url;
                env["Payments__Url"] = paymentUrl;
                env["PaymentProvider__Url"] = sql.SimulatorApp.Urls.Single();
                env["Payments__Token"] = sql.Token;
                env["Rabbit__Enabled"] = "true";
                env["Rabbit__Prefix"] = prefix;
                env["ProductCache__Mode"] = "Redis";
                env["ConnectionStrings__Redis"] = "127.0.0.1:" +
                    (Environment.GetEnvironmentVariable("ORDERFLOW_REDIS_PORT") ?? "16379");
            }
            env["Kafka__BootstrapServers"] = TestStream.Servers;
            env["Kafka__Topic"] = stream.Topic;
            env["Analytics__GroupId"] = stream.Topic;
            env["Analytics__Directory"] = directory;
            if (observe)
            {
                env["Telemetry__Endpoint"] = "http://127.0.0.1:14318/v1/traces";
                env["Telemetry__Metrics"] = "http://127.0.0.1:19090/api/v1/otlp/v1/metrics";
                env["Telemetry__Seq"] = "http://127.0.0.1:15342";
            }
            var process = Process.Start(start)!;
            processes.Add(process);
            return process;
        }

        try
        {
            Launch("Payments", paymentUrl);
            Launch("Api", orderUrl);
            var worker = Launch("Analytics");
            using var http = new HttpClient { BaseAddress = new Uri(orderUrl) };
            await Until(async () =>
            {
                try { return (await http.GetAsync("health/ready")).IsSuccessStatusCode &&
                    (await http.GetAsync(paymentUrl + "health/ready")).IsSuccessStatusCode; }
                catch (HttpRequestException) { return false; }
            });
            http.DefaultRequestHeaders.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            var id = await StreamingTests.Place(http);
            var order = await http.GetFromJsonAsync<OrderResponse>($"api/orders/{id}");
            var product = order!.Items.Single().ProductId;
            for (var i = 0; i < 2; i++)
                (await http.GetAsync($"api/products/{product}")).EnsureSuccessStatusCode();
            Assert.Equal(System.Net.HttpStatusCode.Accepted, (await Queue(http, id)).StatusCode);
            await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
            await Until(() => Task.FromResult(Directory.Exists(directory) && Directory.GetFiles(directory, "*.json").Length == 3));
            if (observe)
            {
                await Task.Delay(6000);
                if (Guid.TryParseExact(Environment.GetEnvironmentVariable("ORDERFLOW_REDIS_LAB"), "N", out var lab))
                {
                    using var stop = Process.Start(new ProcessStartInfo("docker", $"stop orderflow-redis-lab-{lab:N}")
                        { UseShellExecute = false, CreateNoWindow = true })!;
                    await stop.WaitForExitAsync();
                    Assert.Equal(0, stop.ExitCode);
                    var fallback = await http.GetFromJsonAsync<ProductResponse>($"api/products/{product}");
                    Assert.Equal(product, fallback!.Id);
                    Assert.Equal(0, fallback.StockQuantity);
                    (await http.GetAsync("health/ready")).EnsureSuccessStatusCode();
                }
            }
            worker.Kill();
            await worker.WaitForExitAsync();
            Launch("Analytics");
            http.DefaultRequestHeaders.Remove("traceparent");
            var second = await StreamingTests.Place(http);
            var path = $"api/orders/{second}";
            Assert.Equal(System.Net.HttpStatusCode.Created,
                (await http.PostAsJsonAsync(path + "/payments", new { outcome = "failure" })).StatusCode);
            (await http.PostAsync(path + "/cancel", null)).EnsureSuccessStatusCode();
            await Until(() => Task.FromResult(Directory.GetFiles(directory, "*.json").Length == 5));
            if (!observe) return;
            using var probe = new HttpClient();
            await Until(async () =>
            {
                var response = await probe.GetAsync($"http://127.0.0.1:16686/api/v3/traces/{trace}");
                if (!response.IsSuccessStatusCode) return false;
                var raw = await response.Content.ReadAsStringAsync();
                using var document = JsonDocument.Parse(raw);
                var spans = document.RootElement.GetProperty("result")
                    .GetProperty("resourceSpans").EnumerateArray().ToArray();
                return new[] { "outbox.dispatch", "rabbitmq.publish", "rabbitmq.process", "payment.charge",
                    "kafka.publish", "kafka.process", "redis.get" }.All(raw.Contains) && new[] { "orders", "payments", "analytics" }.All(name =>
                        spans.Any(s => s.GetProperty("resource").GetProperty("attributes").EnumerateArray()
                            .Any(a => a.GetProperty("key").GetString() == "service.name" &&
                                a.GetProperty("value").GetProperty("stringValue").GetString() == name)));
            });
            await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "journey.txt"), trace);
            await Task.Delay(5500);
        }
        finally
        {
            foreach (var p in processes)
            {
                if (!p.HasExited) p.Kill();
                await p.WaitForExitAsync();
                p.Dispose();
            }
        }
    }
}
