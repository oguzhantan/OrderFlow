using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using OrderFlow.Domain;
using OrderFlow.Application;
using OrderFlow.Messaging;

namespace OrderFlow.Api;

public sealed class BusinessErrorFilter(ProblemDetailsFactory problems) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        int? status = context.Exception switch
        {
            InvalidInputException => 400,
            MissingProductException => 404,
            ConflictException => 409,
            PaymentUnresolvedException or BrokerUnavailableException => 503,
            _ => null
        };
        if (status is null) return;

        var problem = problems.CreateProblemDetails(context.HttpContext, status, context.Exception.Message);
        context.Result = new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
        context.ExceptionHandled = true;
    }
}
