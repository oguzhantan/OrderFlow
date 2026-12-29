using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddDbContext<OrderFlowDb>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("OrderFlow")
        ?? throw new InvalidOperationException("Configure ConnectionStrings__OrderFlow.")));

var app = builder.Build();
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
