using OrderFlow.Messaging;
using Microsoft.EntityFrameworkCore;

namespace OrderFlow.Payments;

public sealed class PaymentDb(DbContextOptions<PaymentDb> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        OutboxEntry.Configure(model);
        var payment = model.Entity<Payment>();
        payment.HasIndex(p => p.Key).IsUnique();
        // At most one unresolved or approved charge per order, including across replicas.
        payment.HasIndex(p => p.OrderId).IsUnique().HasFilter("[Active] = 1");
        payment.Property(p => p.Version).IsRowVersion();
        payment.Property(p => p.Scenario).HasMaxLength(20);
        payment.Property(p => p.Amount).HasPrecision(23, 2);
        payment.Property(p => p.CreatedAt).HasConversion(d => d, d => DateTime.SpecifyKind(d, DateTimeKind.Utc));
        payment.ToTable(t => t.HasCheckConstraint("CK_Payment_State",
            "Amount > 0 AND OrderId > 0 AND Active = CASE WHEN Successful = 0 THEN 0 ELSE 1 END"));
    }
}

public sealed class Payment
{
    public int Id { get; private set; }
    public required Guid Key { get; init; }
    public required int OrderId { get; init; }
    public required decimal Amount { get; init; }
    public required string Scenario { get; init; }
    public bool? Successful { get; private set; }
    public bool Active { get; private set; } = true;
    public DateTime CreatedAt { get; private set; } = DateTime.UtcNow;
    public byte[] Version { get; private set; } = [];

    public void Confirm(bool approved)
    {
        if (Successful.HasValue) throw new InvalidOperationException("Attempt already confirmed.");
        Successful = approved;
        Active = approved;
    }
}
