using OrderFlow.Telemetry;
using System.Diagnostics;
using FluentValidation;
using MediatR;
using OrderFlow.Application;

namespace OrderFlow.Api;

public static class RequestPipeline
{
    public static void AddUseCases(this IServiceCollection services)
    {
        services.AddMediatR(options =>
        {
            options.RegisterServicesFromAssemblyContaining<GetProduct>();
            options.AddOpenBehavior(typeof(RequestLogging<,>));
            options.AddOpenBehavior(typeof(ExecutionTime<,>));
            options.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });
        services.AddTransient<IValidator<GetProduct>, GetProductValidator>();
        services.AddTransient<IValidator<CreateProduct>, CreateProductValidator>();
        services.AddTransient<IValidator<UpdateProduct>, UpdateProductValidator>();
        services.AddTransient<IValidator<GetOrder>, GetOrderValidator>();
        services.AddTransient<IValidator<PlaceOrder>, PlaceOrderValidator>();
        services.AddTransient<IValidator<CancelOrder>, CancelOrderValidator>();
        services.AddTransient<IValidator<ListPayments>, ListPaymentsValidator>();
        services.AddTransient<IValidator<PayOrder>, PayOrderValidator>();
        services.AddTransient<IValidator<QueuePayment>, QueuePaymentValidator>();
    }
}

public sealed class RequestLogging<TRequest, TResponse>(ILogger<RequestLogging<TRequest, TResponse>> log)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        using var span = System.Diagnostics.Activity.Current == null ? null :
            Signals.Spans.StartActivity(typeof(TRequest).Name);
        log.LogInformation("Handling {RequestType}", typeof(TRequest).Name);
        try
        {
            return await next(ct);
        }
        catch (Exception error)
        {
            log.LogInformation("{RequestType} exited with {ExceptionType}", typeof(TRequest).Name, error.GetType().Name);
            throw;
        }
    }
}

public sealed class ExecutionTime<TRequest, TResponse>(ILogger<ExecutionTime<TRequest, TResponse>> log)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        try { return await next(ct); }
        finally
        {
            log.LogInformation("{RequestType} elapsed {ElapsedMs} ms", typeof(TRequest).Name,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }
}
