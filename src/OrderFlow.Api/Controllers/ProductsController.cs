using Microsoft.AspNetCore.Mvc;
using OrderFlow.Application;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/products")]
public class ProductsController(ProductService products) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<ProductResponse>> List(CancellationToken ct) =>
        (await products.ListAsync(ct)).Select(ProductResponse.From);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ProductResponse>> Get(int id, CancellationToken ct) =>
        await products.GetAsync(id, ct) is { } product ? ProductResponse.From(product) : NotFound();

    [HttpPost]
    public async Task<ActionResult<ProductResponse>> Create(ProductRequest request, CancellationToken ct)
    {
        var product = await products.CreateAsync(request.Name, request.Price, request.StockQuantity, request.IsActive, ct);
        return CreatedAtAction(nameof(Get), new { product.Id }, ProductResponse.From(product));
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<ProductResponse>> Update(int id, ProductRequest request, CancellationToken ct)
    {
        var product = await products.UpdateAsync(id, request.Name, request.Price, request.StockQuantity,
            request.IsActive, request.Version, ct);
        return product is null ? NotFound() : ProductResponse.From(product);
    }
}
