using Microsoft.EntityFrameworkCore;
using OrderFlow.Application;
using OrderFlow.Domain;
using OrderFlow.Streaming;

namespace OrderFlow.Infrastructure;

internal sealed class ProductStore(OrderFlowDb db) : IProductStore
{
    public Task<List<Product>> ListAsync(CancellationToken ct) =>
        db.Products.AsNoTracking().OrderBy(p => p.Id).ToListAsync(ct);

    public Task<Product?> FindAsync(int id, CancellationToken ct) => db.Products.FindAsync([id], ct).AsTask();

    public async Task AddAsync(Product product, CancellationToken ct)
    {
        db.Products.Add(product);
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveUpdateAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Product changed. Reload before updating.");
        }
    }
}

internal sealed class OrderStore(OrderFlowDb db, EventPublisher events) : IOrderStore
{
    public Task<List<Order>> ListAsync(CancellationToken ct) =>
        db.Orders.AsNoTracking().Include(o => o.Items).OrderBy(o => o.Id).ToListAsync(ct);

    public Task<Order?> FindWithItemsAsync(int id, CancellationToken ct) =>
        db.Orders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == id, ct);

    public Task<Dictionary<int, Product>> LoadInventoryAsync(int[] ids, CancellationToken ct) =>
        db.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

    public async Task PlaceAsync(Order order, CancellationToken ct)
    {
        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("A product changed. Refresh stock and prices.");
        }
        events.Publish(BusinessEvent.Created, order.Id, order.Total);
    }

    public async Task SavePaymentStateAsync(Order order, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Another payment attempt changed this order.");
        }
        if (order.Status == OrderStatus.Paid)
            events.Publish(BusinessEvent.Paid, order.Id, order.Total);
    }
}
