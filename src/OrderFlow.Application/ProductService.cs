using OrderFlow.Domain;

namespace OrderFlow.Application;

public interface IProductStore
{
    Task<List<Product>> ListAsync(CancellationToken ct);
    Task<Product?> FindAsync(int id, CancellationToken ct);
    Task AddAsync(Product product, CancellationToken ct);
    Task SaveUpdateAsync(CancellationToken ct);
}

public sealed class ProductService(IProductStore products)
{
    public Task<List<Product>> ListAsync(CancellationToken ct) => products.ListAsync(ct);

    public Task<Product?> GetAsync(int id, CancellationToken ct) => products.FindAsync(id, ct);

    public async Task<Product> CreateAsync(string name, decimal price, int stock, bool active, CancellationToken ct)
    {
        var product = new Product(name, price, stock, active);
        await products.AddAsync(product, ct);
        return product;
    }

    public async Task<Product?> UpdateAsync(int id, string name, decimal price, int stock, bool active,
        byte[]? version, CancellationToken ct)
    {
        if (version is null)
            throw new InvalidInputException("Include the product version when updating.");

        var product = await products.FindAsync(id, ct);
        if (product is null) return null;
        product.Update(name, price, stock, active, version);
        await products.SaveUpdateAsync(ct);
        return product;
    }
}
