using Microsoft.AspNetCore.Mvc;
using OrderFlow.Application;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/orders")]
public class OrdersController(OrderService orders) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<OrderResponse>> List(CancellationToken ct) =>
        (await orders.ListAsync(ct)).Select(OrderResponse.From);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<OrderResponse>> Get(int id, CancellationToken ct) =>
        await orders.GetAsync(id, ct) is { } order ? OrderResponse.From(order) : NotFound();

    [HttpPost]
    public async Task<ActionResult<OrderResponse>> Create(OrderRequest request, CancellationToken ct)
    {
        if (request.Items.Any(i => i is null))
            return Problem(statusCode: 400, title: "Each item must specify a distinct product.");

        var lines = request.Items.Select(i => (i!.ProductId, i.Quantity)).ToArray();
        var order = await orders.PlaceAsync(lines, ct);
        return CreatedAtAction(nameof(Get), new { order.Id }, OrderResponse.From(order));
    }

    [HttpGet("{id:int}/payments")]
    public async Task<ActionResult<IEnumerable<PaymentResponse>>> Payments(int id, CancellationToken ct)
    {
        var attempts = await orders.PaymentsAsync(id, ct);
        return attempts is null ? NotFound() : Ok(attempts.Select(PaymentResponse.From));
    }

    [HttpPost("{id:int}/payments")]
    public async Task<ActionResult<PaymentResponse>> Pay(int id, PaymentRequest request, CancellationToken ct)
    {
        var payment = await orders.PayAsync(id, request.Outcome == "success", ct);
        if (payment is null) return NotFound();
        return CreatedAtAction(nameof(Payments), new { id }, PaymentResponse.From(payment));
    }
}
