using OrderFlow.Messaging;

namespace OrderFlow.Payments;

internal sealed class PaymentRequestHandler(PaymentProcessor processor) : IPaymentHandler
{
    public async Task HandleAsync(PaymentMessage message, CancellationToken ct)
    {
        if (message is not PaymentRequested request) throw new InvalidDataException();
        try
        {
            var receipt = await processor.ChargeAsync(
                new(request.Key, request.OrderId, request.Amount, request.Scenario), ct, request);
            if (receipt is null) throw new RetryPaymentException();
        }
        catch (ChargeConflictException ex)
        {
            throw new InvalidDataException("Conflicting charge request.", ex);
        }
    }
}
