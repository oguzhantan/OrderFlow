using OrderFlow.Application;
using OrderFlow.Messaging;

namespace OrderFlow.Api;

internal sealed class PaymentResultHandler(IOrderStore orders) : IPaymentHandler
{
    public async Task HandleAsync(PaymentMessage message, CancellationToken ct)
    {
        if (message is not (PaymentSucceeded or PaymentFailed)) throw new InvalidDataException();
        var order = await orders.FindWithItemsAsync(message.OrderId, ct);
        if (order is null || order.Total != message.Amount) throw new InvalidDataException("Order mismatch.");
        if (!await orders.ReceiveAsync(message.MessageId, ct)) return;
        // Stale results must never clear a newer reservation.
        if (order.PendingPaymentKey == message.Key)
            order.RecordPayment(message.Key, message is PaymentSucceeded);
        await orders.SavePaymentStateAsync(order, ct);
    }
}
