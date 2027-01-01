using MediatR;
using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record PayOrder(int Id, string Outcome) : IRequest<PaymentReceipt?>;
public sealed record QueuePayment(int Id, string Outcome) : IRequest<Guid?>;

public sealed class PayOrderHandler(PaymentService saga) : IRequestHandler<PayOrder, PaymentReceipt?>
{
    public async Task<PaymentReceipt?> Handle(PayOrder request, CancellationToken ct)
    {
        var order = await saga.ReserveAsync(request.Id, request.Outcome, ct);
        return order is null ? null : await saga.CompleteAsync(order, ct);
    }
}

public sealed class QueuePaymentHandler(PaymentService saga) : IRequestHandler<QueuePayment, Guid?>
{
    public async Task<Guid?> Handle(QueuePayment request, CancellationToken ct)
    {
        var order = await saga.ReserveAsync(request.Id, request.Outcome, ct, queue: true);
        return order?.PendingPaymentKey;
    }
}
