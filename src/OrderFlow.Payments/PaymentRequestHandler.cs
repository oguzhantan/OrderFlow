using OrderFlow.Messaging;

namespace OrderFlow.Payments;

internal sealed class PaymentRequestHandler(PaymentProcessor processor) : IPaymentHandler
{
    public async Task<PaymentMessage?> HandleAsync(PaymentMessage message, CancellationToken ct)
    {
        if (message is not PaymentRequested request) throw new InvalidDataException();
        try
        {
            var receipt = await processor.ChargeAsync(
                new(request.Key, request.OrderId, request.Amount, request.Scenario), ct);
            if (receipt is null) throw new RetryPaymentException();
            return receipt.Successful
                ? new PaymentSucceeded(receipt.Key, receipt.OrderId, receipt.Amount)
                : new PaymentFailed(receipt.Key, receipt.OrderId, receipt.Amount);
        }
        catch (ChargeConflictException ex)
        {
            throw new InvalidDataException("Conflicting charge request.", ex);
        }
    }
}
