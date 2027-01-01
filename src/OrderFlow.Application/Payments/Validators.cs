using FluentValidation;

namespace OrderFlow.Application;

public sealed class ListPaymentsValidator : AbstractValidator<ListPayments>
{
    public ListPaymentsValidator() => RuleFor(x => x.Id).GreaterThan(0).WithErrorCode("MissingResource");
}

public sealed class PayOrderValidator : AbstractValidator<PayOrder>
{
    public PayOrderValidator()
    {
        RuleFor(x => x.Id).GreaterThan(0).WithErrorCode("MissingResource");
        RuleFor(x => x.Outcome).NotEmpty().Matches(@"\A(success|failure|transient|permanent|slow|outage)\z");
    }
}

public sealed class QueuePaymentValidator : AbstractValidator<QueuePayment>
{
    public QueuePaymentValidator() =>
        RuleFor(x => new PayOrder(x.Id, x.Outcome)).SetValidator(new PayOrderValidator()).OverridePropertyName("");
}
