using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Streaming;

namespace OrderFlow.Payments;

public enum ProviderResult { Unknown, Approved, Declined }

public interface IPaymentProvider
{
    Task<ProviderResult> ChargeAsync(Guid key, int orderId, decimal amount, string scenario, CancellationToken ct);
}

public sealed record ChargeRequest(Guid Key, int OrderId, decimal Amount, string Scenario);
public sealed record Receipt(Guid Key, int Id, int OrderId, decimal Amount, bool Successful, DateTime CreatedAt)
{
    public static Receipt From(Payment p) => new(p.Key, p.Id, p.OrderId, p.Amount, p.Successful!.Value, p.CreatedAt);
}

internal sealed class ChargeConflictException : Exception;

internal sealed class PaymentProcessor(PaymentDb db, IPaymentProvider provider, EventPublisher events)
{
    public async Task<Receipt?> ChargeAsync(ChargeRequest input, CancellationToken ct)
    {
        if (input.Key == Guid.Empty || input.OrderId <= 0 || input.Amount is <= 0 or >= 1000000000000000000000m ||
            decimal.Round(input.Amount, 2) != input.Amount ||
            input.Scenario is not ("success" or "failure" or "transient" or "permanent" or "slow" or "outage"))
            throw new InvalidDataException();

        var attempt = await db.Payments.SingleOrDefaultAsync(p => p.Key == input.Key, ct);
        if (attempt is null)
        {
            attempt = new Payment { Key = input.Key, OrderId = input.OrderId, Amount = input.Amount, Scenario = input.Scenario };
            db.Payments.Add(attempt);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                db.ChangeTracker.Clear();
                attempt = await db.Payments.SingleOrDefaultAsync(p => p.Key == input.Key, ct);
                if (attempt is null) throw new ChargeConflictException();
            }
        }

        if (attempt.OrderId != input.OrderId || attempt.Amount != input.Amount || attempt.Scenario != input.Scenario)
            throw new ChargeConflictException();
        if (attempt.Successful.HasValue) return Receipt.From(attempt);

        // The reservation is committed. No SQL transaction spans the provider call.
        var result = await provider.ChargeAsync(input.Key, input.OrderId, input.Amount, input.Scenario, ct);
        if (result == ProviderResult.Unknown) return null;
        attempt.Confirm(result == ProviderResult.Approved);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            events.Publish(attempt.Successful == true ? BusinessEvent.Succeeded : BusinessEvent.Failed,
                attempt.OrderId, attempt.Amount);
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(attempt).ReloadAsync(CancellationToken.None);
            if (!attempt.Successful.HasValue) return null;
        }
        return Receipt.From(attempt);
    }
}
