using MediatR;
using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record OrderLine(int ProductId, int Quantity);
public sealed record PlaceOrder(OrderLine?[] Items) : IRequest<Order>;
public sealed record CancelOrder(int Id) : IRequest<Order?>;

public sealed class PlaceOrderHandler(IOrderStore orders, IProductCache cache) : IRequestHandler<PlaceOrder, Order>
{
    public async Task<Order> Handle(PlaceOrder request, CancellationToken ct)
    {
        var lines = request.Items.Select(item => (item!.ProductId, item.Quantity)).ToArray();
        var ids = lines.Select(l => l.ProductId).ToArray();
        var inventory = await orders.LoadInventoryAsync(ids, ct);
        var order = Order.Place(lines, inventory);
        await orders.PlaceAsync(order, ct);
        await Task.WhenAll(ids.Select(cache.InvalidateAsync));
        return order;
    }
}

public sealed class CancelOrderHandler(IOrderStore orders, IProductCache cache) : IRequestHandler<CancelOrder, Order?>
{
    public async Task<Order?> Handle(CancelOrder request, CancellationToken ct)
    {
        var order = await orders.FindWithItemsAsync(request.Id, ct);
        if (order == null || order.Status == OrderStatus.Cancelled) return order;
        var ids = order.Items.Select(i => i.ProductId).ToArray();
        order.Cancel(await orders.LoadInventoryAsync(ids, ct));
        await orders.SavePaymentStateAsync(order, ct);
        await Task.WhenAll(ids.Select(cache.InvalidateAsync));
        return order;
    }
}
