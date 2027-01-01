using Microsoft.AspNetCore.Mvc;
using OrderFlow.Application;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/orders/{id:int}/payments")]
public class PaymentsController(PaymentService payments) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IEnumerable<PaymentResponse>>> List(int id, CancellationToken ct)
    {
        var attempts = await payments.ListAsync(id, ct);
        return attempts is null ? NotFound() : Ok(attempts.Select(PaymentResponse.From));
    }

    [HttpPost("async")]
    public async Task<IActionResult> QueuePayment(int id, PaymentRequest request, CancellationToken ct)
    {
        var order = await payments.ReserveAsync(id, request.Outcome, ct, queue: true);
        if (order is null) return NotFound();
        var key = order.PendingPaymentKey!.Value;
        return AcceptedAtAction(nameof(List), new { id }, new { orderId = id, paymentKey = key });
    }

    [HttpPost]
    public async Task<ActionResult<PaymentResponse>> Pay(int id, PaymentRequest request, CancellationToken ct)
    {
        var payment = await payments.PayAsync(id, request.Outcome, ct);
        if (payment is null) return NotFound();
        return CreatedAtAction(nameof(List), new { id }, PaymentResponse.From(payment));
    }
}
