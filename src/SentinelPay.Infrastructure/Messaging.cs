using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using SentinelPay.Domain;

namespace SentinelPay.Infrastructure;

public sealed record ReceivedMessage(string MessageId, string Type, byte[] Body, int Attempt);

/// <summary>Falha de negócio permanente: vai direto para a DLQ, sem retry.</summary>
public sealed class PoisonMessageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Barramento RabbitMQ: publisher confirms, filas quorum, retry com atraso (fila .retry com TTL)
/// e dead-letter queue (.dlq) depois de <see cref="MaxAttempts"/> tentativas.
/// </summary>
public sealed class RabbitBus : IAsyncDisposable
{
    public const int MaxAttempts = 3;

    public static readonly (string Queue, string[] Keys)[] Queues =
    [
        ("fraud.payment-requested", [Topics.PaymentRequested]),
        ("ledger.payment-approved", [Topics.PaymentApproved]),
        ("payments.status", [Topics.PaymentApproved, Topics.PaymentRejected, Topics.PaymentSettled]),
    ];

    private readonly IConnection _connection;
    private readonly IChannel _publisher;
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly List<IChannel> _consumers = [];
    private readonly ILogger _log;

    private RabbitBus(IConnection connection, IChannel publisher, ILogger log)
    {
        _connection = connection;
        _publisher = publisher;
        _log = log;
    }

    public static async Task<RabbitBus> ConnectAsync(string uri, string clientName, ILogger log, CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(uri),
            ClientProvidedName = clientName,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
        };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var connection = await factory.CreateConnectionAsync(ct);
                var publisher = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                    ct);
                var bus = new RabbitBus(connection, publisher, log);
                await bus.DeclareTopologyAsync(ct);
                log.LogInformation("RabbitMQ conectado como {Client}", clientName);
                return bus;
            }
            catch (Exception e) when (attempt < 90 && e is not OperationCanceledException)
            {
                log.LogInformation("RabbitMQ indisponível (tentativa {Attempt}): {Message}", attempt, e.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    public async Task PublishAsync(string exchange, string routingKey, string type, string messageId, ReadOnlyMemory<byte> body, int attempt, CancellationToken ct)
    {
        var properties = new BasicProperties
        {
            Persistent = true,
            MessageId = messageId,
            Type = type,
            ContentType = "application/json",
            Headers = new Dictionary<string, object?> { ["x-attempt"] = attempt },
        };

        await _publishLock.WaitAsync(ct);
        try
        {
            await _publisher.BasicPublishAsync(exchange, routingKey, true, properties, body, ct);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public Task PublishEventAsync<T>(string type, string messageId, T evt, CancellationToken ct) =>
        PublishAsync(Topics.Exchange, type, type, messageId, JsonSerializer.SerializeToUtf8Bytes(evt, JsonDefaults.Options), 0, ct);

    /// <summary>Inicia <paramref name="parallelism"/> consumidores (um canal cada, processamento sequencial por canal).</summary>
    public async Task ConsumeAsync(string queue, int parallelism, Func<ReceivedMessage, CancellationToken, Task> handler, CancellationToken ct)
    {
        for (var i = 0; i < parallelism; i++)
        {
            var channel = await _connection.CreateChannelAsync(cancellationToken: ct);
            await channel.BasicQosAsync(0, 10, false, ct);
            _consumers.Add(channel);

            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                var message = new ReceivedMessage(
                    delivery.BasicProperties.MessageId ?? "",
                    delivery.BasicProperties.Type ?? delivery.RoutingKey,
                    delivery.Body.ToArray(),
                    ReadAttempt(delivery.BasicProperties.Headers));
                try
                {
                    await handler(message, ct);
                    await channel.BasicAckAsync(delivery.DeliveryTag, false, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // desligando: a mensagem volta para a fila
                }
                catch (Exception e)
                {
                    await HandleFailureAsync(channel, queue, delivery.DeliveryTag, message, e, ct);
                }
            };

            await channel.BasicConsumeAsync(queue, false, consumer, ct);
        }
    }

    private async Task HandleFailureAsync(IChannel channel, string queue, ulong tag, ReceivedMessage message, Exception error, CancellationToken ct)
    {
        var poison = error is PoisonMessageException or JsonException;
        var next = message.Attempt + 1;
        var target = poison || next >= MaxAttempts ? $"{queue}.dlq" : $"{queue}.retry";
        _log.LogWarning("Falha ao processar {Id} ({Type}) tentativa {Attempt}: {Error}. Enviando para {Target}",
            message.MessageId, message.Type, next, error.Message, target);
        try
        {
            await PublishAsync("", target, message.Type, message.MessageId, message.Body, next, ct);
            await channel.BasicAckAsync(tag, false, ct);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Não foi possível mover {Id} para {Target}; devolvendo para a fila", message.MessageId, target);
            await channel.BasicNackAsync(tag, false, true, ct);
        }
    }

    private static int ReadAttempt(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue("x-attempt", out var value))
        {
            return 0;
        }

        return value switch
        {
            int i => i,
            long l => (int)l,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            _ => 0,
        };
    }

    private async Task DeclareTopologyAsync(CancellationToken ct)
    {
        await _publisher.ExchangeDeclareAsync(Topics.Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);
        foreach (var (queue, keys) in Queues)
        {
            await _publisher.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
            await _publisher.QueueDeclareAsync($"{queue}.retry", durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-message-ttl"] = 1000,
                    ["x-dead-letter-exchange"] = "",
                    ["x-dead-letter-routing-key"] = queue,
                },
                cancellationToken: ct);
            await _publisher.QueueDeclareAsync($"{queue}.dlq", durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
            foreach (var key in keys)
            {
                await _publisher.QueueBindAsync(queue, Topics.Exchange, key, cancellationToken: ct);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var channel in _consumers)
        {
            await channel.CloseAsync();
        }

        await _publisher.CloseAsync();
        await _connection.CloseAsync();
    }
}
