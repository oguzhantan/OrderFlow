using MediatR;
using Microsoft.AspNetCore.Mvc;
using OrderFlow.Application;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/orders")]
public class OrdersController(ISender sender) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<OrderResponse>> List(CancellationToken ct) =>
        (await sender.Send(new ListOrders(), ct)).Select(OrderResponse.From);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<OrderResponse>> Get(int id, CancellationToken ct) =>
        await sender.Send(new GetOrder(id), ct) is { } order ? OrderResponse.From(order) : NotFound();

    [HttpPost("{id:int}/cancel")]
    public async Task<ActionResult<OrderResponse>> Cancel(int id, CancellationToken ct) =>
        await sender.Send(new CancelOrder(id), ct) is { } order ? OrderResponse.From(order) : NotFound();

    [HttpPost]
    public async Task<ActionResult<OrderResponse>> Create(OrderRequest request, CancellationToken ct)
    {
        var order = await sender.Send(request.ToCommand(), ct);
        return CreatedAtAction(nameof(Get), new { order.Id }, OrderResponse.From(order));
    }

}
