using OrderFlow.Telemetry;
using OrderFlow.Api;
using OrderFlow.Application;
using OrderFlow.Infrastructure;
using OrderFlow.Messaging;

if (args.Contains("--probe")) { Environment.ExitCode = await ServiceHealth.ProbeAsync(); return; }
var builder = WebApplication.CreateBuilder(args);
builder.Observe("orders");
if (builder.Configuration["Telemetry:Metrics"] != null)
{
    builder.Services.AddHostedService<Backlog<OrderFlowDb>>();
    builder.Services.AddHostedService<SagaMetrics>();
}
builder.Services.AddControllers(options => options.Filters.Add<BusinessErrorFilter>());
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddUseCases();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddPaymentMessaging<PaymentResultHandler>(Inbox.Results);
builder.Services.AddPaymentsClient(builder.Configuration);
builder.Services.AddOrderFlowSql(builder.Configuration);

builder.Services.AddHostedService<ReconciliationWorker>();
builder.Services.AddHostedService<OutboxPublisher<OrderFlowDb>>();

var app = builder.Build();
app.MeasureRequests();
app.MapProbes<OrderFlowDb>();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (app.Environment.IsDevelopment())
    app.MapOpenApi();

if (!app.Environment.IsDevelopment() || app.Urls.Any(url => url.StartsWith("https://")) ||
    builder.Configuration["urls"]?.Contains("https://") == true)
    app.UseHttpsRedirection();
app.MapControllers();
app.Run();

public partial class Program;
