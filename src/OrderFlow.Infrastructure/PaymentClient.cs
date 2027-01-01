using System.Net.Http.Json;
using System.Text.Json;
using OrderFlow.Application;
using OrderFlow.Domain;
using Polly.CircuitBreaker;

namespace OrderFlow.Infrastructure;

internal sealed class PaymentClient(HttpClient http) : IPaymentClient
{
    private sealed record WireReceipt(Guid Key, int Id, int OrderId, decimal Amount, bool? Successful, DateTime CreatedAt)
    {
        public PaymentReceipt Validate(int orderId)
        {
            if (Key == Guid.Empty || Id <= 0 || OrderId != orderId || Amount <= 0 ||
                Successful is null || CreatedAt == default)
                throw new PaymentUnresolvedException();
            return new(Key, Id, OrderId, Amount, Successful.Value, CreatedAt);
        }
    }

    public async Task<PaymentReceipt> ChargeAsync(Guid key, int orderId, decimal amount, string scenario, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "internal/payments")
        {
            Content = JsonContent.Create(new { key, orderId, amount, scenario })
        };
        return (await SendAsync<WireReceipt>(request, ct)).Validate(orderId);
    }

    public async Task<List<PaymentReceipt>> ListAsync(int orderId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"internal/payments/{orderId}");
        var rows = await SendAsync<List<WireReceipt?>>(request, ct);
        return rows.Select(r => r?.Validate(orderId) ?? throw new PaymentUnresolvedException()).ToList();
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                throw new ConflictException("Payment reservation conflicts with the recorded attempt.");
            if (response.StatusCode != System.Net.HttpStatusCode.OK) throw new PaymentUnresolvedException();
            return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new PaymentUnresolvedException();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or
            BrokenCircuitException or OperationCanceledException or JsonException or IOException or NotSupportedException)
        {
            throw new PaymentUnresolvedException();
        }
    }
}
