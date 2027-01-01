using OrderFlow.Domain;

namespace OrderFlow.Application;

public interface IOrderStore
{
    Task<List<Order>> ListAsync(CancellationToken ct);
    Task<Order?> FindWithItemsAsync(int id, CancellationToken ct);
    Task<Dictionary<int, Product>> LoadInventoryAsync(int[] ids, CancellationToken ct);
    Task PlaceAsync(Order order, CancellationToken ct);
    Task<bool> ReceiveAsync(string messageId, CancellationToken ct);
    Task SavePaymentStateAsync(Order order, CancellationToken ct, bool enqueue = false);
}

public sealed class OrderService(IOrderStore orders, IProductCache cache)
{
    public Task<List<Order>> ListAsync(CancellationToken ct) => orders.ListAsync(ct);

    public Task<Order?> GetAsync(int id, CancellationToken ct) => orders.FindWithItemsAsync(id, ct);

    public async Task<Order?> CancelAsync(int id, CancellationToken ct)
    {
        var order = await orders.FindWithItemsAsync(id, ct);
        if (order == null || order.Status == OrderStatus.Cancelled) return order;
        var ids = order.Items.Select(i => i.ProductId).ToArray();
        order.Cancel(await orders.LoadInventoryAsync(ids, ct));
        await orders.SavePaymentStateAsync(order, ct);
        await Task.WhenAll(ids.Select(cache.InvalidateAsync));
        return order;
    }

    public async Task<Order> PlaceAsync((int ProductId, int Quantity)[] lines, CancellationToken ct)
    {
        var ids = lines.Select(l => l.ProductId).ToArray();
        var inventory = await orders.LoadInventoryAsync(ids, ct);
        var order = Order.Place(lines, inventory);
        await orders.PlaceAsync(order, ct);
        // Commit succeeded. Request cancellation must not skip eviction.
        await Task.WhenAll(ids.Select(cache.InvalidateAsync));
        return order;
    }

}
