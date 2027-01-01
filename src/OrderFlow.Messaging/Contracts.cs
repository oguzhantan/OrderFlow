using System.Text.Json;

namespace OrderFlow.Messaging;

public abstract record PaymentMessage(Guid Key, int OrderId, decimal Amount)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string MessageId => $"{Key:N}:{Routing.Key(this)}";
}
public sealed record PaymentRequested(Guid Key, int OrderId, decimal Amount, string Scenario)
    : PaymentMessage(Key, OrderId, Amount);
public sealed record PaymentSucceeded(Guid Key, int OrderId, decimal Amount)
    : PaymentMessage(Key, OrderId, Amount);
public sealed record PaymentFailed(Guid Key, int OrderId, decimal Amount)
    : PaymentMessage(Key, OrderId, Amount);

public interface IPaymentHandler
{
    Task HandleAsync(PaymentMessage message, CancellationToken ct);
}

public sealed class BrokerUnavailableException(Exception? inner = null)
    : Exception("Payment publication unconfirmed. Retry the original outcome.", inner);

public sealed class RetryPaymentException() : Exception("Provider outcome is not confirmed.");

public enum Inbox { Requests, Results }

internal static class Routing
{
    public const string Requested = "payment.requested";
    public const string Succeeded = "payment.succeeded";
    public const string Failed = "payment.failed";

    public static string Key(PaymentMessage message) => message switch
    {
        PaymentRequested => Requested,
        PaymentSucceeded => Succeeded,
        PaymentFailed => Failed,
        _ => throw new InvalidDataException()
    };

    public static PaymentMessage Decode(string route, ReadOnlySpan<byte> data)
    {
        PaymentMessage? message = route switch
        {
            Requested => JsonSerializer.Deserialize<PaymentRequested>(data),
            Succeeded => JsonSerializer.Deserialize<PaymentSucceeded>(data),
            Failed => JsonSerializer.Deserialize<PaymentFailed>(data),
            _ => null
        };
        if (message is null || message.Key == Guid.Empty || message.Amount <= 0 || message.OrderId <= 0)
            throw new InvalidDataException("Invalid payment message.");
        return message;
    }
}
