using OrderFlow.Domain;

namespace OrderFlow.Application;

public enum ProviderResult { Unknown, Approved, Declined }

public interface IPaymentProvider
{
    Task<ProviderResult> ChargeAsync(Guid key, int orderId, decimal amount, string scenario, CancellationToken ct);
}

public sealed class PaymentUnresolvedException() : Exception(
    "Payment outcome unknown. Check payment history and retry the same outcome after the provider recovers.");

public sealed class PaymentService(IOrderStore orders, IPaymentProvider provider)
{
    public Task<List<Payment>?> ListAsync(int id, CancellationToken ct) => orders.ListPaymentsAsync(id, ct);

    public async Task<Payment?> PayAsync(int id, string scenario, CancellationToken ct)
    {
        var order = await orders.FindWithItemsAsync(id, ct);
        if (order is null) return null;

        var isNew = order.PendingPaymentKey is null;
        var key = order.BeginPayment(scenario);
        if (isNew) await orders.ReservePaymentAsync(ct);

        // No transaction spans the HTTP call. All retries use the committed key.
        var result = await provider.ChargeAsync(key, id, order.Total, scenario, ct);
        var successful = result switch
        {
            ProviderResult.Approved => true,
            ProviderResult.Declined => false,
            _ => throw new PaymentUnresolvedException()
        };

        var payment = order.RecordPayment(key, successful);
        // A disconnect after confirmation must not cancel the final SQL save.
        await orders.RecordAsync(order, payment, CancellationToken.None);
        return payment;
    }
}
