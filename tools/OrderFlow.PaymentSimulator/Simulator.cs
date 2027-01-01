using System.Collections.Concurrent;
using System.Text.Json;

namespace OrderFlow.PaymentSimulator;

public static class Simulator
{
    public static Task Main() => Build(Path.Combine(Directory.GetCurrentDirectory(), ".payment-ledger"), 5287).RunAsync();

    public static WebApplication Build(string directory, int port = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(port != 0 && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
            ? "http://+:8080" : $"http://127.0.0.1:{port}");
        builder.Services.AddSingleton(new Ledger(directory));
        var app = builder.Build();
        app.MapPost("/charges", HandleAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(Charge charge, HttpRequest request, Ledger ledger)
    {
        if (!Guid.TryParse(request.Headers["Idempotency-Key"], out var key) || charge.OrderId <= 0 ||
            charge.Amount <= 0 || charge.Scenario is not ("success" or "failure" or "transient" or "permanent" or "slow" or "outage"))
            return Results.BadRequest();

        var attempt = ledger.CountRequest(key);
        if ((charge.Scenario == "transient" && attempt == 1) || (charge.Scenario == "outage" && attempt <= 3))
            return Results.StatusCode(503);

        var receipt = ledger.GetOrCreate(key, charge);
        if (receipt.Charge != charge) return Results.Conflict();

        // The transfer is durable before the artificial network delay.
        if (charge.Scenario == "slow" && attempt <= 3)
            await Task.Delay(TimeSpan.FromSeconds(2), request.HttpContext.RequestAborted);

        return Results.Json(new { key, charge.OrderId, charge.Amount, receipt.Successful },
            statusCode: charge.Scenario == "permanent" ? 422 : 200);
    }
}

public sealed record Charge(int OrderId, decimal Amount, string Scenario);
public sealed record Receipt(Charge Charge, bool Successful);

public sealed class Ledger(string directory)
{
    private readonly ConcurrentDictionary<Guid, int> requests = new();
    private readonly Lock sync = new();
    public int CountRequest(Guid key) => requests.AddOrUpdate(key, 1, (_, count) => count + 1);
    public int Requests(Guid key) => requests.GetValueOrDefault(key);
    public int TotalRequests => requests.Values.Sum();

    public Receipt GetOrCreate(Guid key, Charge charge)
    {
        lock (sync)
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{key:N}.json");
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Receipt>(File.ReadAllText(path)) ?? throw new InvalidDataException();

            var receipt = new Receipt(charge, charge.Scenario is not ("failure" or "permanent"));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(receipt));
            File.Move(temporary, path);
            return receipt;
        }
    }
}
