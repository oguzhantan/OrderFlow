using OrderFlow.Domain;

namespace OrderFlow.Application;

public interface IOrderStore
{
    Task<List<Order>> ListAsync(CancellationToken ct);
    Task<Order?> FindWithItemsAsync(int id, CancellationToken ct);
    Task<Dictionary<int, Product>> LoadInventoryAsync(int[] ids, CancellationToken ct);
    Task PlaceAsync(Order order, CancellationToken ct);
    Task<List<Payment>?> ListPaymentsAsync(int orderId, CancellationToken ct);
    Task RecordAsync(Order order, Payment payment, CancellationToken ct);
    Task ReservePaymentAsync(CancellationToken ct);
}

public sealed class OrderService(IOrderStore orders, IProductCache cache)
{
    public Task<List<Order>> ListAsync(CancellationToken ct) => orders.ListAsync(ct);

    public Task<Order?> GetAsync(int id, CancellationToken ct) => orders.FindWithItemsAsync(id, ct);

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
