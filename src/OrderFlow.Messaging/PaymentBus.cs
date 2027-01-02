using OrderFlow.Telemetry;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OrderFlow.Messaging;

public static class Registration
{
    public static void AddPaymentMessaging<T>(this IServiceCollection services, Inbox inbox)
        where T : class, IPaymentHandler
    {
        services.AddSingleton<Delivery>();
        services.AddScoped<IPaymentHandler, T>();
        services.AddSingleton(sp => new Topology(sp.GetRequiredService<IConfiguration>()["Rabbit:Prefix"] ?? "orderflow.v1"));
        services.AddSingleton(sp => new PaymentBus(inbox, sp.GetRequiredService<Topology>(),
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<PaymentBus>>()));
        services.AddHostedService(sp => sp.GetRequiredService<PaymentBus>());
    }
}

public sealed class PaymentBus(Inbox inbox, Topology topology, IConfiguration config,
    IServiceScopeFactory scopes, ILogger<PaymentBus> logger) : BackgroundService
{
    private volatile IConnection? connection;
    public bool Ready => connection?.IsOpen == true;

    public Task PublishAsync(PaymentMessage message, CancellationToken ct) =>
        SendAsync(topology.Exchange, Routing.Key(message), message.Key, 0,
            JsonSerializer.SerializeToUtf8Bytes(message, message.GetType()), ct);

    private async Task SendAsync(string exchange, string route, Guid key, int retries, ReadOnlyMemory<byte> body,
        CancellationToken ct)
    {
        using var producer = Signals.Spans.StartActivity("rabbitmq.publish", ActivityKind.Producer);
        var active = connection;
        if (active is not { IsOpen: true }) throw new BrokerUnavailableException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // A private channel avoids concurrent publishing on the same AMQP channel.
            await using var channel = await active.CreateChannelAsync(new CreateChannelOptions(true, true), timeout.Token);
            var properties = new BasicProperties
            {
                Persistent = true, ContentType = "application/json", MessageId = $"{key:N}:{route}",
                CorrelationId = key.ToString("N"), Headers = new Dictionary<string, object?> { ["attempt"] = retries }
            };
            if (Activity.Current?.Id is { } parent) properties.Headers!["traceparent"] = Encoding.UTF8.GetBytes(parent);
            if (Activity.Current?.TraceStateString is { } state) properties.Headers!["tracestate"] = Encoding.UTF8.GetBytes(state);
            await channel.BasicPublishAsync(exchange, route, mandatory: true, properties, body, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            producer?.SetStatus(ActivityStatusCode.Error);
            throw new BrokerUnavailableException(ex);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (config["Rabbit:Enabled"] == "false" || string.IsNullOrEmpty(config["Rabbit:Password"])) return;
        var factory = new ConnectionFactory
        {
            HostName = config["Rabbit:Host"] ?? "127.0.0.1",
            Port = int.Parse(config["Rabbit:Port"] ?? "15673"),
            UserName = "orderflow", Password = config["Rabbit:Password"]!,
            AutomaticRecoveryEnabled = false, RequestedConnectionTimeout = TimeSpan.FromSeconds(3)
        };
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var active = await factory.CreateConnectionAsync(stoppingToken);
                await using var channel = await active.CreateChannelAsync(cancellationToken: stoppingToken);
                var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, _) => { lost.TrySetResult(); return Task.CompletedTask; };
                await topology.DeclareAsync(channel, stoppingToken);
                await channel.BasicQosAsync(0, 1, false, stoppingToken);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.UnregisteredAsync += (_, _) => { lost.TrySetResult(); return Task.CompletedTask; };
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    try
                    {
                        await ProcessAsync(channel, delivery, stoppingToken);
                    }
                    catch (Exception)
                    {
                        // Closing the consumer channel returns the unacknowledged delivery to RabbitMQ.
                        logger.LogWarning("Delivery interrupted. Reconnecting {Inbox}.", inbox);
                        lost.TrySetResult();
                    }
                };
                connection = active;
                await channel.BasicConsumeAsync(inbox == Inbox.Requests ? topology.Requests : topology.Results,
                    autoAck: false, consumer: consumer, cancellationToken: stoppingToken);
                await lost.Task.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { logger.LogWarning("RabbitMQ unavailable for {Inbox}.", inbox); }
            finally { connection = null; }

            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task ProcessAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var headers = delivery.BasicProperties.Headers;
        string? Header(string key) => headers?.TryGetValue(key, out var bytes) == true && bytes is byte[] raw
            ? Encoding.UTF8.GetString(raw) : null;
        using var span = Signals.Resume("rabbitmq.process", ActivityKind.Consumer, Header("traceparent"), Header("tracestate"));
        int retries = headers?.TryGetValue("attempt", out var value) == true ? value as int? ?? -1 : 0;
        PaymentMessage? message = null;
        try
        {
            if (retries is < 0 or > 3) throw new InvalidDataException("Invalid retry count.");
            message = Routing.Decode(delivery.RoutingKey, delivery.Body.Span);
            if (delivery.BasicProperties.MessageId != message.MessageId)
                throw new InvalidDataException("Message ID does not match routing key and attempt.");
            Signals.Identify(message.OrderId, message.MessageId);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPaymentHandler>().HandleAsync(message, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Signals.Count("rabbit_error");
            span?.SetStatus(ActivityStatusCode.Error);
            if (message is null || ex is InvalidDataException || retries >= 3)
            {
                logger.LogWarning("Dead-lettering {Route} after {Retries} retries.", delivery.RoutingKey, retries);
                await channel.BasicRejectAsync(delivery.DeliveryTag, false, ct);
                return;
            }

            logger.LogWarning("Scheduling retry {Attempt} for {Route}.", retries + 1, delivery.RoutingKey);
            await SendAsync(topology.RetryExchange, delivery.RoutingKey, message.Key, retries + 1, delivery.Body, ct);
            await channel.BasicAckAsync(delivery.DeliveryTag, false, ct);
            return;
        }

        Signals.Count("rabbit_processed");
        logger.LogInformation("Processed {Route}", delivery.RoutingKey);
        await channel.BasicAckAsync(delivery.DeliveryTag, false, ct);
    }
}
