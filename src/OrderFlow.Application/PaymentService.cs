using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record PaymentReceipt(Guid Key, int Id, int OrderId, decimal Amount, bool Successful, DateTime CreatedAt);

public interface IPaymentClient
{
    Task<PaymentReceipt> ChargeAsync(Guid key, int orderId, decimal amount, string scenario, CancellationToken ct);
    Task<List<PaymentReceipt>> ListAsync(int orderId, CancellationToken ct);
}

public sealed class PaymentUnresolvedException() : Exception(
    "Payment service unavailable or outcome unknown. Check history and retry the original outcome.");

public sealed class PaymentService(IOrderStore orders, IPaymentClient payments)
{
    public async Task<List<PaymentReceipt>?> ListAsync(int id, CancellationToken ct)
    {
        if (await orders.FindWithItemsAsync(id, ct) is null) return null;
        return await payments.ListAsync(id, ct);
    }

    public async Task<Order?> ReserveAsync(int id, string scenario, CancellationToken ct)
    {
        var order = await orders.FindWithItemsAsync(id, ct);
        if (order is null) return null;

        var isNew = order.PendingPaymentKey is null;
        order.BeginPayment(scenario);
        if (isNew) await orders.SavePaymentStateAsync(order, ct);
        return order;
    }

    public async Task<PaymentReceipt?> PayAsync(int id, string scenario, CancellationToken ct)
    {
        var order = await ReserveAsync(id, scenario, ct);
        if (order is null) return null;
        var key = order.PendingPaymentKey!.Value;

        // Replaying an unresolved order reuses the key even if Payments already committed.
        var receipt = await payments.ChargeAsync(key, id, order.Total, scenario, ct);
        if (receipt.Key != key || receipt.OrderId != id || receipt.Amount != order.Total)
            throw new PaymentUnresolvedException();

        order.RecordPayment(key, receipt.Successful);
        await orders.SavePaymentStateAsync(order, CancellationToken.None);
        return receipt;
    }
}
