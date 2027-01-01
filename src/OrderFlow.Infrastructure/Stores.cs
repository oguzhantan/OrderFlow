using Microsoft.Data.SqlClient;
using OrderFlow.Messaging;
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

internal sealed class OrderStore(OrderFlowDb db, Delivery events) : IOrderStore
{
    public Task<List<Order>> ListAsync(CancellationToken ct) =>
        db.Orders.AsNoTracking().Include(o => o.Items).OrderBy(o => o.Id).ToListAsync(ct);

    public Task<Order?> FindWithItemsAsync(int id, CancellationToken ct) =>
        db.Orders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == id, ct);

    public Task<Dictionary<int, Product>> LoadInventoryAsync(int[] ids, CancellationToken ct) =>
        db.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

    public async Task PlaceAsync(Order order, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("A product changed. Refresh stock and prices.");
        }
        events.Enqueue(db, BusinessEvent.Create(BusinessEvent.Created, order.Id, order.Total));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<bool> ReceiveAsync(string messageId, CancellationToken ct)
    {
        if (await db.Set<InboxEntry>().AnyAsync(x => x.MessageId == messageId, ct)) return false;
        db.Add(new InboxEntry { MessageId = messageId });
        return true;
    }

    public async Task SavePaymentStateAsync(Order order, CancellationToken ct, bool enqueue = false)
    {
        if (enqueue)
            events.Enqueue(db, new PaymentRequested(order.PendingPaymentKey!.Value, order.Id,
                order.Total, order.PendingScenario!));
        if (order.Status == OrderStatus.Paid && db.Entry(order).Property(o => o.Status).IsModified)
            events.Enqueue(db, BusinessEvent.Create(BusinessEvent.Paid, order.Id, order.Total));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Order or inventory changed. Refresh before retrying.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 1205 or 2601 or 2627 })
        {
            throw new ConflictException("Concurrent order change. Reload the current state.");
        }
    }
}
