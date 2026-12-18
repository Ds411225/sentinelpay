using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using SentinelPay.Domain;
using SentinelPay.Infrastructure;
using static SentinelPay.Infrastructure.Db;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

var dataSource = new NpgsqlDataSourceBuilder(Env.Get("PG_CONNECTION")).Build();
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton(sp => RabbitBus
    .ConnectAsync(Env.Get("RABBIT_URI"), "payments-api", sp.GetRequiredService<ILogger<RabbitBus>>(), CancellationToken.None)
    .GetAwaiter().GetResult());
builder.Services.AddHostedService(sp =>
    new OutboxRelay(dataSource, sp.GetRequiredService<RabbitBus>(), "payments", sp.GetRequiredService<ILogger<OutboxRelay>>()));
builder.Services.AddHostedService<StatusProjector>();

var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "payments-api" }));

app.MapPost("/payments", async (PaymentRequest body, HttpRequest http, NpgsqlDataSource db, CancellationToken ct) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    var errors = body.Validate(key);
    if (errors.Count > 0)
    {
        return Results.ValidationProblem(errors);
    }

    var paymentId = Guid.NewGuid();
    await using var conn = await db.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await using (var insert = new NpgsqlCommand(
        """
        insert into payments.payments(id, idempotency_key, customer_id, merchant_id, amount, currency, country, device_id, status)
        values (@id, @key, @customer, @merchant, @amount, @currency, @country, @device, 'pending')
        on conflict (idempotency_key) do nothing
        """, conn, tx))
    {
        insert.Parameters.Add(P("id", NpgsqlDbType.Uuid, paymentId));
        insert.Parameters.Add(P("key", NpgsqlDbType.Text, key));
        insert.Parameters.Add(P("customer", NpgsqlDbType.Text, body.CustomerId));
        insert.Parameters.Add(P("merchant", NpgsqlDbType.Text, body.MerchantId));
        insert.Parameters.Add(P("amount", NpgsqlDbType.Numeric, body.Amount));
        insert.Parameters.Add(P("currency", NpgsqlDbType.Text, body.Currency.ToUpperInvariant()));
        insert.Parameters.Add(P("country", NpgsqlDbType.Text, body.Country.ToUpperInvariant()));
        insert.Parameters.Add(P("device", NpgsqlDbType.Text, body.DeviceId));

        if (await insert.ExecuteNonQueryAsync(ct) == 0)
        {
            await tx.RollbackAsync(ct);
            var existing = await PaymentStore.FindByKeyAsync(db, key, ct);
            if (existing is null)
            {
                return Results.Problem("conflito de idempotência", statusCode: 409);
            }

            // mesma chave com corpo diferente é erro do cliente, não replay
            var sameRequest = existing.CustomerId == body.CustomerId && existing.Amount == body.Amount && existing.MerchantId == body.MerchantId;
            return sameRequest
                ? Results.Ok(existing)
                : Results.Problem("Idempotency-Key já usada com outro pagamento", statusCode: 409);
        }
    }

    var evt = new PaymentRequested(paymentId, body.CustomerId, body.MerchantId, body.Amount, body.Currency.ToUpperInvariant(),
        body.Country.ToUpperInvariant(), body.DeviceId, DateTimeOffset.UtcNow);
    await EnqueueAsync(conn, tx, "payments", Topics.PaymentRequested, evt, ct);
    await tx.CommitAsync(ct);
    return Results.Accepted($"/payments/{paymentId}", new { id = paymentId, status = "pending" });
});

app.MapGet("/payments/{id:guid}", async (Guid id, NpgsqlDataSource db, CancellationToken ct) =>
    await PaymentStore.FindAsync(db, id, ct) is { } payment ? Results.Ok(payment) : Results.NotFound());

app.Run();

public sealed record PaymentRequest(string CustomerId, string MerchantId, decimal Amount, string Currency, string Country, string DeviceId)
{
    public Dictionary<string, string[]> Validate(string idempotencyKey)
    {
        var errors = new Dictionary<string, string[]>();
        if (idempotencyKey.Length is 0 or > 64)
        {
            errors["Idempotency-Key"] = ["cabeçalho obrigatório (até 64 caracteres)"];
        }

        if (string.IsNullOrWhiteSpace(CustomerId) || CustomerId.Length > 40)
        {
            errors[nameof(CustomerId)] = ["obrigatório (até 40 caracteres)"];
        }

        if (string.IsNullOrWhiteSpace(MerchantId) || MerchantId.Length > 40)
        {
            errors[nameof(MerchantId)] = ["obrigatório (até 40 caracteres)"];
        }

        if (Amount <= 0 || Amount > 100_000m || decimal.Round(Amount, 2) != Amount)
        {
            errors[nameof(Amount)] = ["entre 0,01 e 100.000,00 com no máximo 2 casas"];
        }

        if (Currency is not { Length: 3 })
        {
            errors[nameof(Currency)] = ["código ISO de 3 letras"];
        }

        if (Country is not { Length: 2 })
        {
            errors[nameof(Country)] = ["código ISO de 2 letras"];
        }

        if (string.IsNullOrWhiteSpace(DeviceId) || DeviceId.Length > 64)
        {
            errors[nameof(DeviceId)] = ["obrigatório (até 64 caracteres)"];
        }

        return errors;
    }
}

public sealed record PaymentView(
    Guid Id,
    string CustomerId,
    string MerchantId,
    decimal Amount,
    string Currency,
    string Country,
    string Status,
    int? RiskScore,
    string? DecidedBy,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public static class PaymentStore
{
    private const string Columns =
        "id, customer_id, merchant_id, amount, currency, country, status, risk_score, decided_by, reason, created_at, updated_at";

    public static Task<PaymentView?> FindAsync(NpgsqlDataSource db, Guid id, CancellationToken ct) =>
        QueryAsync(db, $"select {Columns} from payments.payments where id = @v", P("v", NpgsqlDbType.Uuid, id), ct);

    public static Task<PaymentView?> FindByKeyAsync(NpgsqlDataSource db, string key, CancellationToken ct) =>
        QueryAsync(db, $"select {Columns} from payments.payments where idempotency_key = @v", P("v", NpgsqlDbType.Text, key), ct);

    private static async Task<PaymentView?> QueryAsync(NpgsqlDataSource db, string sql, NpgsqlParameter parameter, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(sql);
        cmd.Parameters.Add(parameter);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            return null;
        }

        return new PaymentView(
            r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetDecimal(3), r.GetString(4), r.GetString(5), r.GetString(6),
            r.IsDBNull(7) ? null : r.GetInt32(7),
            r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9),
            r.GetFieldValue<DateTimeOffset>(10),
            r.GetFieldValue<DateTimeOffset>(11));
    }
}

/// <summary>Projeta o status do pagamento a partir dos eventos. Só avança: pending → approved → settled, ou → rejected.</summary>
public sealed class StatusProjector(RabbitBus bus, NpgsqlDataSource db, ILogger<StatusProjector> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Db.WaitUntilReadyAsync(db, log, stoppingToken);
        await bus.ConsumeAsync("payments.status", 2, HandleAsync, stoppingToken);
    }

    private async Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        Guid id;
        string status;
        int? score = null;
        string? decidedBy = null, reason = null;
        switch (message.Type)
        {
            case Topics.PaymentApproved:
                var approved = Deserialize<PaymentApproved>(message);
                (id, status, score, decidedBy, reason) = (approved.PaymentId, "approved", approved.RiskScore, approved.DecidedBy, approved.Rationale);
                break;
            case Topics.PaymentRejected:
                var rejected = Deserialize<PaymentRejected>(message);
                (id, status, score, decidedBy, reason) = (rejected.PaymentId, "rejected", rejected.RiskScore, rejected.DecidedBy, rejected.Reason);
                break;
            case Topics.PaymentSettled:
                (id, status) = (Deserialize<PaymentSettled>(message).PaymentId, "settled");
                break;
            default:
                throw new PoisonMessageException($"tipo inesperado: {message.Type}");
        }

        await using var cmd = db.CreateCommand(
            """
            update payments.payments set
              status = case when (case @s when 'approved' then 1 else 2 end) >
                                 (case status when 'pending' then 0 when 'approved' then 1 else 2 end)
                            then @s else status end,
              risk_score = coalesce(@score, risk_score),
              decided_by = coalesce(@by, decided_by),
              reason = coalesce(@reason, reason),
              updated_at = now()
            where id = @id
            """);
        cmd.Parameters.Add(P("s", NpgsqlDbType.Text, status));
        cmd.Parameters.Add(P("score", NpgsqlDbType.Integer, score));
        cmd.Parameters.Add(P("by", NpgsqlDbType.Text, decidedBy));
        cmd.Parameters.Add(P("reason", NpgsqlDbType.Text, reason));
        cmd.Parameters.Add(P("id", NpgsqlDbType.Uuid, id));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static T Deserialize<T>(ReceivedMessage message) =>
        JsonSerializer.Deserialize<T>(message.Body, JsonDefaults.Options) ?? throw new PoisonMessageException("payload vazio");
}
