using MediatR;
using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record ListPayments(int Id) : IRequest<List<PaymentReceipt>?>;

public sealed class ListPaymentsHandler(IOrderStore orders, IPaymentClient payments)
    : IRequestHandler<ListPayments, List<PaymentReceipt>?>
{
    public async Task<List<PaymentReceipt>?> Handle(ListPayments request, CancellationToken ct)
    {
        if (await orders.FindWithItemsAsync(request.Id, ct) is null) return null;
        return await payments.ListAsync(request.Id, ct);
    }
}
