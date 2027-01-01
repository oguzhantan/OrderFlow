using FluentValidation;

namespace OrderFlow.Application;

public sealed class GetOrderValidator : AbstractValidator<GetOrder>
{
    public GetOrderValidator() => RuleFor(x => x.Id).GreaterThan(0).WithErrorCode("MissingResource");
}

public sealed class CancelOrderValidator : AbstractValidator<CancelOrder>
{
    public CancelOrderValidator() => RuleFor(x => x.Id).GreaterThan(0).WithErrorCode("MissingResource");
}

public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrder>
{
    public PlaceOrderValidator()
    {
        RuleFor(x => x.Items).Must(items => items is { Length: >= 1 and <= 100 })
            .WithMessage("Specify 1 to 100 lines with positive quantities.");
        RuleForEach(x => x.Items).NotNull().WithMessage("Each item must specify a distinct product.")
            .WithErrorCode("InvalidInput")
            .Must(item => item is null || item is { ProductId: > 0, Quantity: > 0 })
            .WithMessage("Product and quantity must be positive.");
    }
}
