using OrderFlow.Domain;

namespace OrderFlow.Application;

// Never share a tracked entity or a mutable rowversion between requests.
public sealed record ProductSnapshot(int Id, string Name, decimal Price, int StockQuantity,
    bool IsActive, DateTime CreatedAt, string Version)
{
    public static ProductSnapshot From(Product product) =>
        new(product.Id, product.Name, product.Price, product.StockQuantity, product.IsActive,
            product.CreatedAt, Convert.ToBase64String(product.Version));
}

public interface IProductCache
{
    Task<ProductSnapshot?> GetAsync(int id, Func<CancellationToken, Task<ProductSnapshot?>> load, CancellationToken ct);
    Task InvalidateAsync(int id);
}
