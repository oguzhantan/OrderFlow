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

    [HttpPost("{id:int}/cancel")]
    public async Task<ActionResult<OrderResponse>> Cancel(int id, CancellationToken ct) =>
        await orders.CancelAsync(id, ct) is { } order ? OrderResponse.From(order) : NotFound();

    [HttpPost]
    public async Task<ActionResult<OrderResponse>> Create(OrderRequest request, CancellationToken ct)
    {
        if (request.Items.Any(i => i is null))
            return Problem(statusCode: 400, title: "Each item must specify a distinct product.");

        var lines = request.Items.Select(i => (i!.ProductId, i.Quantity)).ToArray();
        var order = await orders.PlaceAsync(lines, ct);
        return CreatedAtAction(nameof(Get), new { order.Id }, OrderResponse.From(order));
    }

}
