using FluentValidation;

namespace OrderFlow.Application;

public sealed class GetProductValidator : AbstractValidator<GetProduct>
{
    public GetProductValidator() => RuleFor(x => x.Id).GreaterThan(0).WithErrorCode("MissingResource");
}

public sealed class CreateProductValidator : AbstractValidator<CreateProduct>
{
    public CreateProductValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Price).InclusiveBetween(0.01m, 999999999.99m)
            .Must(price => decimal.Round(price, 2) == price).WithMessage("Use at most two decimal places.");
        RuleFor(x => x.StockQuantity).GreaterThanOrEqualTo(0);
    }
}

public sealed class UpdateProductValidator : AbstractValidator<UpdateProduct>
{
    public UpdateProductValidator()
    {
        RuleFor(x => x.Id).GreaterThan(0).WithErrorCode("MissingResource");
        RuleFor(x => x.Version).NotNull().WithMessage("Include the product version when updating.")
            .WithErrorCode("InvalidInput").Must(v => v is null || v.Length == 8);
        RuleFor(x => new CreateProduct(x.Name, x.Price, x.StockQuantity, x.IsActive))
            .SetValidator(new CreateProductValidator()).OverridePropertyName("");
    }
}
