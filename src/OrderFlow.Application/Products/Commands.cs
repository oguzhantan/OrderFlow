using MediatR;
using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record CreateProduct(string Name, decimal Price, int StockQuantity, bool IsActive) : IRequest<Product>;
public sealed record UpdateProduct(int Id, string Name, decimal Price, int StockQuantity, bool IsActive,
    byte[]? Version) : IRequest<Product?>;

public sealed class CreateProductHandler(IProductStore products, IProductCache cache)
    : IRequestHandler<CreateProduct, Product>
{
    public async Task<Product> Handle(CreateProduct request, CancellationToken ct)
    {
        var product = new Product(request.Name, request.Price, request.StockQuantity, request.IsActive);
        await products.AddAsync(product, ct);
        await cache.InvalidateAsync(product.Id);
        return product;
    }
}

public sealed class UpdateProductHandler(IProductStore products, IProductCache cache)
    : IRequestHandler<UpdateProduct, Product?>
{
    public async Task<Product?> Handle(UpdateProduct request, CancellationToken ct)
    {
        var product = await products.FindAsync(request.Id, ct);
        if (product is null) return null;
        product.Update(request.Name, request.Price, request.StockQuantity, request.IsActive, request.Version!);
        await products.SaveUpdateAsync(ct);
        await cache.InvalidateAsync(request.Id);
        return product;
    }
}
