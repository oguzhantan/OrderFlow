using RabbitMQ.Client;

namespace OrderFlow.Messaging;

public sealed class Topology(string prefix)
{
    public string Exchange => prefix + ".payments";
    public string RetryExchange => Exchange + ".retry";
    public string DeadExchange => Exchange + ".dead";
    public string DeadQueue => Exchange + ".dlq";
    public string Requests => Exchange + ".requests";
    public string Results => Exchange + ".results";

    public async Task DeclareAsync(IChannel channel, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(RetryExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(DeadExchange, ExchangeType.Fanout, durable: true, cancellationToken: ct);

        await DeclareQueue(DeadQueue, null);
        await channel.QueueBindAsync(DeadQueue, DeadExchange, "", cancellationToken: ct);
        await DeclareQueue(Requests, DeadExchange);
        await DeclareQueue(Results, DeadExchange);
        await DeclareQueue(Exchange + ".delay", Exchange, 2000);
        foreach (var route in new[] { Routing.Requested, Routing.Succeeded, Routing.Failed })
        {
            await channel.QueueBindAsync(route == Routing.Requested ? Requests : Results, Exchange, route, cancellationToken: ct);
            await channel.QueueBindAsync(Exchange + ".delay", RetryExchange, route, cancellationToken: ct);
        }

        async Task DeclareQueue(string name, string? destination, int? ttl = null)
        {
            var args = new Dictionary<string, object?> { ["x-queue-type"] = "quorum" };
            if (destination != null)
            {
                args["x-dead-letter-exchange"] = destination;
                args["x-dead-letter-strategy"] = "at-least-once";
                args["x-overflow"] = "reject-publish";
                args["x-delivery-limit"] = 10;
            }
            if (ttl.HasValue) args["x-message-ttl"] = ttl.Value;
            await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false,
                arguments: args, cancellationToken: ct);
        }
    }
}
