using OrderFlow.Domain;

namespace OrderFlow.Application;

public interface IProductStore
{
    Task<List<Product>> ListAsync(CancellationToken ct);
    Task<Product?> FindAsync(int id, CancellationToken ct);
    Task AddAsync(Product product, CancellationToken ct);
    Task SaveUpdateAsync(CancellationToken ct);
}
