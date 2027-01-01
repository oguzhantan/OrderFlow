using MediatR;
using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record ListOrders : IRequest<List<Order>>;
public sealed record GetOrder(int Id) : IRequest<Order?>;

public sealed class ListOrdersHandler(IOrderStore orders) : IRequestHandler<ListOrders, List<Order>>
{
    public Task<List<Order>> Handle(ListOrders request, CancellationToken ct) => orders.ListAsync(ct);
}

public sealed class GetOrderHandler(IOrderStore orders) : IRequestHandler<GetOrder, Order?>
{
    public Task<Order?> Handle(GetOrder request, CancellationToken ct) => orders.FindWithItemsAsync(request.Id, ct);
}
