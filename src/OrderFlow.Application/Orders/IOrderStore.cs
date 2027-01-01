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
