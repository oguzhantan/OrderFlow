using MediatR;
using Microsoft.AspNetCore.Mvc;
using OrderFlow.Application;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/orders/{id:int}/payments")]
public class PaymentsController(ISender sender) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IEnumerable<PaymentResponse>>> List(int id, CancellationToken ct)
    {
        var attempts = await sender.Send(new ListPayments(id), ct);
        return attempts is null ? NotFound() : Ok(attempts.Select(PaymentResponse.From));
    }

    [HttpPost("async")]
    public async Task<IActionResult> QueuePayment(int id, PaymentRequest request, CancellationToken ct)
    {
        var key = await sender.Send(new QueuePayment(id, request.Outcome), ct);
        if (key is null) return NotFound();
        return AcceptedAtAction(nameof(List), new { id }, new { orderId = id, paymentKey = key });
    }

    [HttpPost]
    public async Task<ActionResult<PaymentResponse>> Pay(int id, PaymentRequest request, CancellationToken ct)
    {
        var payment = await sender.Send(new PayOrder(id, request.Outcome), ct);
        if (payment is null) return NotFound();
        return CreatedAtAction(nameof(List), new { id }, PaymentResponse.From(payment));
    }
}
