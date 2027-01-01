using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Messaging;
using OrderFlow.Streaming;

namespace OrderFlow.Payments;

public static class PaymentHost
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var config = builder.Configuration;
        if (config["urls"] is null) builder.WebHost.UseUrls("http://127.0.0.1:5288");
        builder.Services.AddDbContext<PaymentDb>(options => options.UseSqlServer(
            config.GetConnectionString("Payments") ?? throw new InvalidOperationException("Configure ConnectionStrings__Payments.")));
        builder.Services.AddPaymentProvider(config);
        builder.Services.AddScoped<PaymentProcessor>();
        builder.Services.AddSingleton<EventPublisher>();
        builder.Services.AddPaymentMessaging<PaymentRequestHandler>(Inbox.Requests);
        builder.Services.AddHostedService<OutboxPublisher<PaymentDb>>();
        builder.Services.AddProblemDetails();
        var app = builder.Build();
        var secret = config["Payments:Token"];
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32)
            throw new InvalidOperationException("Configure Payments__Token.");
        var expected = Encoding.UTF8.GetBytes(secret);
        app.UseExceptionHandler();
        app.Use(async (ctx, next) =>
        {
            var supplied = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-OrderFlow-Key"].ToString());
            if (!CryptographicOperations.FixedTimeEquals(expected, supplied))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            await next();
        });
        app.MapPost("/internal/payments", async Task<IResult> (ChargeRequest input, PaymentProcessor processor, CancellationToken ct) =>
        {
            try
            {
                var receipt = await processor.ChargeAsync(input, ct);
                return receipt is null ? Results.StatusCode(503) : Results.Ok(receipt);
            }
            catch (InvalidDataException) { return Results.BadRequest(); }
            catch (ChargeConflictException) { return Results.Conflict(); }
        });
        app.MapGet("/internal/payments/{orderId:int}", async (int orderId, PaymentDb db, CancellationToken ct) =>
            (await db.Payments.AsNoTracking().Where(p => p.OrderId == orderId && p.Successful != null)
                .OrderBy(p => p.Id).ToListAsync(ct)).Select(Receipt.From));
        return app;
    }
}
