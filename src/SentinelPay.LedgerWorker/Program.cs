using System.Globalization;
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
    .ConnectAsync(Env.Get("RABBIT_URI"), "ledger-worker", sp.GetRequiredService<ILogger<RabbitBus>>(), CancellationToken.None)
    .GetAwaiter().GetResult());
builder.Services.AddSingleton<LedgerStats>();
builder.Services.AddHostedService<LedgerConsumer>();
builder.Services.AddHostedService(sp =>
    new OutboxRelay(dataSource, sp.GetRequiredService<RabbitBus>(), "ledger", sp.GetRequiredService<ILogger<OutboxRelay>>()));

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "ledger-worker" }));
app.MapGet("/stats", (LedgerStats stats) => Results.Ok(stats.Snapshot()));
app.Run();

public sealed class TransientFailureException(string message) : Exception(message);

public sealed class LedgerStats
{
    private long _posted, _duplicates, _injected;

    public void Posted() => Interlocked.Increment(ref _posted);

    public void Duplicate() => Interlocked.Increment(ref _duplicates);

    public void Injected() => Interlocked.Increment(ref _injected);

    public object Snapshot() => new
    {
        journalsPosted = Interlocked.Read(ref _posted),
        duplicatesIgnored = Interlocked.Read(ref _duplicates),
        injectedFailures = Interlocked.Read(ref _injected),
    };
}

/// <summary>
/// Consome payment.approved e grava o lançamento em partidas dobradas.
/// Dupla proteção contra lançamento em dobro: inbox por mensagem + unique(payment_id) no diário.
/// LEDGER_FAIL_RATE injeta falhas transitórias na primeira tentativa para exercitar o caminho de retry.
/// </summary>
public sealed class LedgerConsumer(RabbitBus bus, NpgsqlDataSource db, LedgerStats stats, ILogger<LedgerConsumer> log) : BackgroundService
{
    private readonly double _failRate = double.TryParse(Env.Optional("LEDGER_FAIL_RATE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Db.WaitUntilReadyAsync(db, log, stoppingToken);
        await bus.ConsumeAsync("ledger.payment-approved", 4, HandleAsync, stoppingToken);
    }

    private async Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<PaymentApproved>(message.Body, JsonDefaults.Options)
            ?? throw new PoisonMessageException("payment.approved vazio");
        var postings = LedgerRules.ForPayment(evt.CustomerId, evt.MerchantId, evt.Amount);

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (!await TryMarkProcessedAsync(conn, tx, "ledger", message.MessageId, ct))
        {
            stats.Duplicate();
            await tx.RollbackAsync(ct);
            return;
        }

        var journalId = Guid.NewGuid();
        await using (var journal = new NpgsqlCommand(
            "insert into ledger.journal(id, payment_id) values (@j, @p) on conflict (payment_id) do nothing", conn, tx))
        {
            journal.Parameters.Add(P("j", NpgsqlDbType.Uuid, journalId));
            journal.Parameters.Add(P("p", NpgsqlDbType.Uuid, evt.PaymentId));
            if (await journal.ExecuteNonQueryAsync(ct) == 0)
            {
                // mesmo pagamento chegou com outro message id (ex.: relay republicou): já lançado
                stats.Duplicate();
                await tx.CommitAsync(ct);
                return;
            }
        }

        foreach (var posting in postings)
        {
            await using var insert = new NpgsqlCommand(
                """
                insert into ledger.postings(journal_id, account_id, amount) values (@j, @a, @v);
                insert into ledger.accounts(id, balance) values (@a, @v)
                on conflict (id) do update set balance = ledger.accounts.balance + excluded.balance, updated_at = now();
                """, conn, tx);
            insert.Parameters.Add(P("j", NpgsqlDbType.Uuid, journalId));
            insert.Parameters.Add(P("a", NpgsqlDbType.Text, posting.AccountId));
            insert.Parameters.Add(P("v", NpgsqlDbType.Numeric, posting.Amount));
            await insert.ExecuteNonQueryAsync(ct);
        }

        if (message.Attempt == 0 && _failRate > 0 && Random.Shared.NextDouble() < _failRate)
        {
            stats.Injected();
            throw new TransientFailureException("falha injetada antes do commit (rollback)");
        }

        await EnqueueAsync(conn, tx, "ledger", Topics.PaymentSettled, new PaymentSettled(evt.PaymentId, journalId, DateTimeOffset.UtcNow), ct);
        await tx.CommitAsync(ct);
        stats.Posted();
    }
}
