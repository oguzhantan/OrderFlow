using System.Globalization;

namespace OrderFlow.Streaming;

public sealed record BusinessEvent(Guid EventId, string EventType, DateTimeOffset Timestamp,
    string CorrelationId, int SchemaVersion, int OrderId, decimal Amount)
{
    public const string Topic = "orderflow.business.v1";
    public const string Created = "OrderCreated";
    public const string Paid = "OrderPaid";
    public const string Succeeded = "PaymentSucceeded";
    public const string Failed = "PaymentFailed";

    public static BusinessEvent Create(string type, int orderId, decimal amount) =>
        new(Guid.NewGuid(), type, DateTimeOffset.UtcNow, $"order:{Key(orderId)}", 1, orderId, amount);

    public static string Key(int orderId) => orderId.ToString(CultureInfo.InvariantCulture);
}
