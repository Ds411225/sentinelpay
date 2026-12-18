using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using SentinelPay.Domain;

namespace SentinelPay.Infrastructure;

public static class Env
{
    public static string Get(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"variável de ambiente {name} não definida");

    public static string? Optional(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    public static Uri BaseUri(string value) => new(value.EndsWith('/') ? value : value + "/");
}

public static class Db
{
    public static NpgsqlParameter P(string name, NpgsqlDbType type, object? value) =>
        new(name, type) { Value = value ?? DBNull.Value };

    /// <summary>Inbox: true se a mensagem ainda não foi processada por este consumidor.</summary>
    public static async Task<bool> TryMarkProcessedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string consumer, string messageId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "insert into messaging.inbox(consumer, message_id) values (@c, @m) on conflict do nothing", conn, tx);
        cmd.Parameters.Add(P("c", NpgsqlDbType.Text, consumer));
        cmd.Parameters.Add(P("m", NpgsqlDbType.Text, messageId));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Outbox: o evento é gravado na mesma transação do estado de negócio.</summary>
    public static async Task EnqueueAsync<T>(NpgsqlConnection conn, NpgsqlTransaction tx, string source, string type, T evt, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "insert into messaging.outbox(source, message_id, type, payload) values (@s, @id, @t, @p)", conn, tx);
        cmd.Parameters.Add(P("s", NpgsqlDbType.Text, source));
        cmd.Parameters.Add(P("id", NpgsqlDbType.Uuid, Guid.NewGuid()));
        cmd.Parameters.Add(P("t", NpgsqlDbType.Text, type));
        cmd.Parameters.Add(P("p", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(evt, JsonDefaults.Options)));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task WaitUntilReadyAsync(NpgsqlDataSource dataSource, ILogger log, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var cmd = dataSource.CreateCommand("select count(*) from messaging.outbox");
                await cmd.ExecuteScalarAsync(ct);
                return;
            }
            catch (Exception e) when (attempt < 90 && e is not OperationCanceledException)
            {
                log.LogInformation("Postgres indisponível (tentativa {Attempt}): {Message}", attempt, e.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }
}

/// <summary>
/// Relay do Transactional Outbox: lê eventos não publicados (FOR UPDATE SKIP LOCKED, várias réplicas em paralelo),
/// publica com confirmação do broker e marca como publicados. Entrega at-least-once; consumidores deduplicam pelo inbox.
/// </summary>
public sealed class OutboxRelay(NpgsqlDataSource dataSource, RabbitBus bus, string source, ILogger<OutboxRelay> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Db.WaitUntilReadyAsync(dataSource, log, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await PublishBatchAsync(stoppingToken) == 0)
                {
                    await Task.Delay(100, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Falha no relay do outbox ({Source})", source);
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    private async Task<int> PublishBatchAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var rows = new List<(long Id, Guid MessageId, string Type, string Payload)>();
        await using (var select = new NpgsqlCommand(
            """
            select id, message_id, type, payload::text from messaging.outbox
            where source = @s and published_at is null
            order by id limit 200 for update skip locked
            """, conn, tx))
        {
            select.Parameters.Add(Db.P("s", NpgsqlDbType.Text, source));
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add((reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        if (rows.Count == 0)
        {
            await tx.CommitAsync(ct);
            return 0;
        }

        foreach (var row in rows)
        {
            await bus.PublishAsync(Topics.Exchange, row.Type, row.Type, row.MessageId.ToString(), Encoding.UTF8.GetBytes(row.Payload), 0, ct);
        }

        await using (var update = new NpgsqlCommand("update messaging.outbox set published_at = now() where id = any(@ids)", conn, tx))
        {
            update.Parameters.Add(Db.P("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, rows.Select(r => r.Id).ToArray()));
            await update.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return rows.Count;
    }
}
