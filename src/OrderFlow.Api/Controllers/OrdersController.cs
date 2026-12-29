using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Api.Domain;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/orders")]
public class OrdersController(OrderFlowDb db) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<OrderResponse>> List(CancellationToken ct) =>
        (await db.Orders.AsNoTracking().Include(o => o.Items).OrderBy(o => o.Id)
            .ToListAsync(ct)).Select(OrderResponse.From);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<OrderResponse>> Get(int id, CancellationToken ct) =>
        await db.Orders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == id, ct) is Order order
            ? OrderResponse.From(order) : NotFound();

    [HttpPost]
    public async Task<ActionResult<OrderResponse>> Create(OrderRequest request, CancellationToken ct)
    {
        if (request.Items.Any(i => i is null) ||
            request.Items.DistinctBy(i => i!.ProductId).Count() != request.Items.Count)
            return Problem(statusCode: 400, title: "Each item must specify a distinct product.");

        var ids = request.Items.Select(i => i!.ProductId).ToArray();
        var products = await db.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var order = new Order();
        foreach (var line in request.Items.OfType<ItemRequest>())
        {
            if (!products.TryGetValue(line.ProductId, out var product))
                return Problem(statusCode: 404, title: $"Product {line.ProductId} was not found.");
            if (!product.IsActive || product.StockQuantity < line.Quantity)
                return Problem(statusCode: 409, title: $"Product {product.Id} is inactive or has insufficient stock.");

            product.StockQuantity -= line.Quantity;
            order.Items.Add(new OrderItem { ProductId = product.Id, UnitPrice = product.Price, Quantity = line.Quantity });
        }

        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync(ct);
            return CreatedAtAction(nameof(Get), new { order.Id }, OrderResponse.From(order));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(statusCode: 409, title: "A product changed. Refresh stock and prices.");
        }
    }

    [HttpGet("{id:int}/payments")]
    public async Task<ActionResult<IEnumerable<PaymentResponse>>> Payments(int id, CancellationToken ct)
    {
        if (!await db.Orders.AnyAsync(o => o.Id == id, ct)) return NotFound();
        var attempts = await db.Payments.AsNoTracking().Where(p => p.OrderId == id)
            .OrderBy(p => p.Id).ToListAsync(ct);
        return Ok(attempts.Select(PaymentResponse.From));
    }

    [HttpPost("{id:int}/payments")]
    public async Task<ActionResult<PaymentResponse>> Pay(int id, PaymentRequest request, CancellationToken ct)
    {
        var order = await db.Orders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == id, ct);
        if (order is null) return NotFound();
        if (order.Status == OrderStatus.Paid)
            return Problem(statusCode: 409, title: "Order already paid.");

        var payment = new Payment { OrderId = id, Amount = order.Total, Successful = request.Outcome == "success" };
        db.Payments.Add(payment);
        if (payment.Successful) order.Status = OrderStatus.Paid;
        // Check the order version even when a failed attempt leaves the status unchanged.
        db.Entry(order).Property(o => o.Status).IsModified = true;
        try
        {
            await db.SaveChangesAsync(ct);
            return CreatedAtAction(nameof(Payments), new { id }, PaymentResponse.From(payment));
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Problem(statusCode: 409, title: "Another payment attempt changed this order.");
        }
    }
}
