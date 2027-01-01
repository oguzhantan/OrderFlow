using Microsoft.EntityFrameworkCore;
using OrderFlow.Domain;

namespace OrderFlow.Infrastructure;

public class OrderFlowDb(DbContextOptions<OrderFlowDb> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Payment> Payments => Set<Payment>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        var product = model.Entity<Product>();
        product.Property(p => p.Name).HasMaxLength(150);
        product.Property(p => p.Price).HasPrecision(11, 2);
        product.Property(p => p.Version).IsRowVersion();
        product.ToTable(t => t.HasCheckConstraint("CK_Product_Values",
            "Price > 0 AND StockQuantity >= 0 AND LEN(TRIM(Name)) > 0"));

        var order = model.Entity<Order>();
        order.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        order.Property(o => o.Version).IsRowVersion();
        order.Property(o => o.PendingScenario).HasMaxLength(20);
        order.ToTable(t => t.HasCheckConstraint("CK_Order_PendingPayment",
            "(PendingPaymentKey IS NULL AND PendingScenario IS NULL) OR " +
            "(PendingPaymentKey IS NOT NULL AND PendingScenario IS NOT NULL AND Status = 'PendingPayment')"));
        order.ToTable(t => t.HasCheckConstraint("CK_Order_Status", "Status IN ('PendingPayment','Paid')"));

        var item = model.Entity<OrderItem>();
        item.HasKey(i => new { i.OrderId, i.ProductId });
        item.Property(i => i.UnitPrice).HasPrecision(11, 2);
        item.HasOne<Product>().WithMany().HasForeignKey(i => i.ProductId).OnDelete(DeleteBehavior.Restrict);
        item.ToTable("OrderItems", t => t.HasCheckConstraint("CK_Item_Values", "Quantity > 0 AND UnitPrice > 0"));

        var payment = model.Entity<Payment>();
        payment.Property(p => p.Amount).HasPrecision(23, 2);
        payment.HasOne<Order>().WithMany().HasForeignKey(p => p.OrderId);
        payment.HasIndex(p => p.OrderId).IsUnique().HasFilter("[Successful] = 1");
        payment.ToTable(t => t.HasCheckConstraint("CK_Payment_Amount", "Amount > 0"));

        foreach (var entity in model.Model.GetEntityTypes())
            if (entity.FindProperty("CreatedAt") is { } timestamp)
                model.Entity(entity.ClrType).Property<DateTime>(timestamp.Name)
                    .HasConversion(d => d, d => DateTime.SpecifyKind(d, DateTimeKind.Utc));
    }
}
