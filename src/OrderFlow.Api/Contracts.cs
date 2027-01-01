using System.ComponentModel.DataAnnotations;
using OrderFlow.Domain;
using OrderFlow.Application;

namespace OrderFlow.Api;

public record ProductRequest(
    [Required, MaxLength(150)] string Name,
    [Range(typeof(decimal), "0.01", "999999999.99", ParseLimitsInInvariantCulture = true)] decimal Price,
    [Range(0, int.MaxValue)] [property: System.Text.Json.Serialization.JsonRequired] int StockQuantity,
    bool IsActive = true,
    [MinLength(8), MaxLength(8)] byte[]? Version = null)
{
    public CreateProduct ToCreate() => new(Name, Price, StockQuantity, IsActive);
    public UpdateProduct ToUpdate(int id) => new(id, Name, Price, StockQuantity, IsActive, Version);
}

public record ProductResponse(int Id, string Name, decimal Price, int StockQuantity, bool IsActive, DateTime CreatedAt, byte[] Version)
{
    public static ProductResponse From(Product p) =>
        new(p.Id, p.Name, p.Price, p.StockQuantity, p.IsActive, p.CreatedAt, p.Version);

    public static ProductResponse From(ProductSnapshot p) =>
        new(p.Id, p.Name, p.Price, p.StockQuantity, p.IsActive, p.CreatedAt, Convert.FromBase64String(p.Version));
}

public record ItemRequest([Range(1, int.MaxValue)] int ProductId, [Range(1, int.MaxValue)] int Quantity);
public record OrderRequest([Required, MinLength(1), MaxLength(100)] List<ItemRequest?> Items)
{
    public PlaceOrder ToCommand() =>
        new(Items.Select(i => i is null ? null : new OrderLine(i.ProductId, i.Quantity)).ToArray());
}
public record ItemResponse(int ProductId, int Quantity, decimal UnitPrice);
public record OrderResponse(int Id, string Status, decimal Total, DateTime CreatedAt, ItemResponse[] Items)
{
    public static OrderResponse From(Order order) =>
        new(order.Id, order.Status.ToString(), order.Total, order.CreatedAt,
            order.Items.OrderBy(i => i.ProductId)
                .Select(i => new ItemResponse(i.ProductId, i.Quantity, i.UnitPrice)).ToArray());
}

public record PaymentRequest([Required, RegularExpression("success|failure|transient|permanent|slow|outage")] string Outcome);
public record PaymentResponse(int Id, int OrderId, decimal Amount, bool Successful, DateTime CreatedAt)
{
    public static PaymentResponse From(PaymentReceipt p) => new(p.Id, p.OrderId, p.Amount, p.Successful, p.CreatedAt);
}
