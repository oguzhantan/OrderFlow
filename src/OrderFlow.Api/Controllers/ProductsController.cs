using MediatR;
using Microsoft.AspNetCore.Mvc;
using OrderFlow.Application;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/products")]
public class ProductsController(ISender sender) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<ProductResponse>> List(CancellationToken ct) =>
        (await sender.Send(new ListProducts(), ct)).Select(ProductResponse.From);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ProductResponse>> Get(int id, CancellationToken ct) =>
        await sender.Send(new GetProduct(id), ct) is { } product ? ProductResponse.From(product) : NotFound();

    [HttpPost]
    public async Task<ActionResult<ProductResponse>> Create(ProductRequest request, CancellationToken ct)
    {
        var product = await sender.Send(request.ToCreate(), ct);
        return CreatedAtAction(nameof(Get), new { product.Id }, ProductResponse.From(product));
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<ProductResponse>> Update(int id, ProductRequest request, CancellationToken ct)
    {
        var product = await sender.Send(request.ToUpdate(id), ct);
        return product is null ? NotFound() : ProductResponse.From(product);
    }
}
