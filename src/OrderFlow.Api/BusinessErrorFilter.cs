using FluentValidation;
using Microsoft.AspNetCore.Mvc.ModelBinding;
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
        if (context.Exception is ValidationException validation)
        {
            var failures = validation.Errors.ToList();
            var fields = new ModelStateDictionary();
            foreach (var error in failures.Where(e => e.ErrorCode is not ("MissingResource" or "InvalidInput")))
                fields.AddModelError(error.PropertyName, error.ErrorMessage);

            var input = failures.FirstOrDefault(e => e.ErrorCode == "InvalidInput");
            ProblemDetails body = fields.ErrorCount > 0
                ? problems.CreateValidationProblemDetails(context.HttpContext, fields)
                : input != null
                    ? problems.CreateProblemDetails(context.HttpContext, 400, input.ErrorMessage)
                    : problems.CreateProblemDetails(context.HttpContext, 404);
            context.Result = new ObjectResult(body) { StatusCode = body.Status, ContentTypes = { "application/problem+json" } };
            context.ExceptionHandled = true;
            return;
        }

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
