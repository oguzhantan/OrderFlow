using OrderFlow.Telemetry;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OrderFlow.Payments;

public static class PaymentRegistration
{
    public static IServiceCollection AddPaymentProvider(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient<IPaymentProvider, PaymentProvider>(client =>
        {
            var url = new Uri(configuration["PaymentProvider:Url"] ?? "http://127.0.0.1:5287/");
            if ((!url.IsLoopback && url.Host != "simulator" && url.Host != "s11-sim") || url.Scheme != Uri.UriSchemeHttp)
                throw new InvalidOperationException("The simulator requires a local HTTP address.");
            client.BaseAddress = url;
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 4096;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        .AddResilienceHandler("charges", pipeline =>
        {
            // Count exhausted logical calls, not their individual retries.
            pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                SamplingDuration = TimeSpan.FromSeconds(15),
                MinimumThroughput = 2,
                FailureRatio = 0.75,
                BreakDuration = TimeSpan.FromSeconds(4)
            });
            pipeline.AddRetry(new HttpRetryStrategyOptions
            {
                OnRetry = _ =>
                {
                    Signals.Count("provider_retry");
                    return default;
                },
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromMilliseconds(100),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldRetryAfterHeader = false
            });
            pipeline.AddTimeout(new TimeoutStrategyOptions
            {
                Timeout = TimeSpan.FromMilliseconds(750),
                OnTimeout = _ =>
                {
                    Signals.Count("provider_timeout");
                    return default;
                }
            });
        });
        return services;
    }
}

internal sealed class PaymentProvider(HttpClient client, ILogger<PaymentProvider> logger) : IPaymentProvider
{
    private sealed record Receipt(Guid Key, int OrderId, decimal Amount, bool? Successful);

    public async Task<ProviderResult> ChargeAsync(Guid key, int orderId, decimal amount, string scenario,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { orderId, amount, scenario }),
                System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", key.ToString("N"));
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity))
                return ProviderResult.Unknown;

            var receipt = await response.Content.ReadFromJsonAsync<Receipt>(ct);
            if (receipt?.Key != key || receipt.OrderId != orderId || receipt.Amount != amount)
                return ProviderResult.Unknown;
            return receipt.Successful switch
            {
                true when response.StatusCode == HttpStatusCode.OK => ProviderResult.Approved,
                false => ProviderResult.Declined,
                _ => ProviderResult.Unknown
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or TimeoutRejectedException or BrokenCircuitException
                or OperationCanceledException or JsonException or IOException or NotSupportedException)
        {
            logger.LogWarning("Unconfirmed payment for order {OrderId} ({Reason})", orderId, ex.GetType().Name);
            return ProviderResult.Unknown;
        }
    }
}
