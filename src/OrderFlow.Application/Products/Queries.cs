using MediatR;
using OrderFlow.Domain;

namespace OrderFlow.Application;

public sealed record ListProducts : IRequest<List<Product>>;
public sealed record GetProduct(int Id) : IRequest<ProductSnapshot?>;

public sealed class ListProductsHandler(IProductStore products) : IRequestHandler<ListProducts, List<Product>>
{
    public Task<List<Product>> Handle(ListProducts request, CancellationToken ct) => products.ListAsync(ct);
}

public sealed class GetProductHandler(IProductStore products, IProductCache cache)
    : IRequestHandler<GetProduct, ProductSnapshot?>
{
    public Task<ProductSnapshot?> Handle(GetProduct request, CancellationToken ct) =>
        cache.GetAsync(request.Id, async token => await products.FindAsync(request.Id, token) is { } product
            ? ProductSnapshot.From(product) : null, ct);
}
