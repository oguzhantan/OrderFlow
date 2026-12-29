using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Api.Domain;

namespace OrderFlow.Api.Controllers;

[ApiController, Route("api/products")]
public class ProductsController(OrderFlowDb db) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<ProductResponse>> List(CancellationToken ct) =>
        (await db.Products.AsNoTracking().OrderBy(p => p.Id).ToListAsync(ct)).Select(ProductResponse.From);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ProductResponse>> Get(int id, CancellationToken ct) =>
        await db.Products.FindAsync([id], ct) is Product p ? ProductResponse.From(p) : NotFound();

    [HttpPost]
    public async Task<ActionResult<ProductResponse>> Create(ProductRequest request, CancellationToken ct)
    {
        var product = new Product { Name = request.Name.Trim(), Price = request.Price,
            StockQuantity = request.StockQuantity, IsActive = request.IsActive };
        db.Products.Add(product);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { product.Id }, ProductResponse.From(product));
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<ProductResponse>> Update(int id, ProductRequest request, CancellationToken ct)
    {
        if (request.Version is null)
            return Problem(statusCode: 400, title: "Include the product version when updating.");

        var product = await db.Products.FindAsync([id], ct);
        if (product is null) return NotFound();
        if (!product.Version.SequenceEqual(request.Version))
            return Problem(statusCode: 409, title: "Product changed. Reload before updating.");

        product.Name = request.Name.Trim();
        product.Price = request.Price;
        product.StockQuantity = request.StockQuantity;
        product.IsActive = request.IsActive;
        try
        {
            await db.SaveChangesAsync(ct);
            return ProductResponse.From(product);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(statusCode: 409, title: "Product changed. Reload before updating.");
        }
    }
}
