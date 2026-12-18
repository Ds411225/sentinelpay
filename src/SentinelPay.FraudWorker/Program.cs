using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using SentinelPay.Ai;
using SentinelPay.Ai.Mcp;
using SentinelPay.Domain;
using SentinelPay.Infrastructure;
using static SentinelPay.Infrastructure.Db;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

var dataSource = new NpgsqlDataSourceBuilder(Env.Get("PG_CONNECTION")).Build();
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton(sp => RabbitBus
    .ConnectAsync(Env.Get("RABBIT_URI"), "fraud-worker", sp.GetRequiredService<ILogger<RabbitBus>>(), CancellationToken.None)
    .GetAwaiter().GetResult());

// ferramentas via MCP (serviço fraud-mcp)
builder.Services.AddSingleton<IToolExecutor>(_ => new McpHttpClient(
    new HttpClient { BaseAddress = Env.BaseUri(Env.Get("MCP_URL")), Timeout = TimeSpan.FromSeconds(10) },
    Env.Optional("MCP_TOKEN")));

// LLM: endpoint compatível com Chat Completions se configurado; senão o modelo roteirizado determinístico
builder.Services.AddSingleton<ILlmClient>(_ => Env.Optional("LLM_BASE_URL") is { } llmUrl
    ? new OpenAiCompatibleClient(
        new HttpClient { BaseAddress = Env.BaseUri(llmUrl), Timeout = TimeSpan.FromSeconds(30) },
        Env.Optional("LLM_MODEL") ?? "gpt-4o-mini",
        Env.Optional("LLM_API_KEY"))
    : new ScriptedLlmClient());
builder.Services.AddSingleton(sp => new FraudAnalystAgent(sp.GetRequiredService<ILlmClient>(), sp.GetRequiredService<IToolExecutor>()));
builder.Services.AddSingleton<FraudStats>();
builder.Services.AddHostedService<FraudConsumer>();
builder.Services.AddHostedService(sp =>
    new OutboxRelay(dataSource, sp.GetRequiredService<RabbitBus>(), "fraud", sp.GetRequiredService<ILogger<OutboxRelay>>()));

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "fraud-worker" }));
app.MapGet("/stats", (FraudStats stats) => Results.Ok(stats.Snapshot()));
app.Run();

public sealed record Decision(bool Approved, int Score, string Band, string DecidedBy, string Rationale, string[] PolicyRefs, AgentDecision? Agent);

public sealed class FraudStats
{
    private long _rules, _agent, _fallback, _duplicates;

    public void Rules() => Interlocked.Increment(ref _rules);

    public void Agent() => Interlocked.Increment(ref _agent);

    public void Fallback() => Interlocked.Increment(ref _fallback);

    public void Duplicate() => Interlocked.Increment(ref _duplicates);

    public object Snapshot() => new
    {
        decidedByRules = Interlocked.Read(ref _rules),
        decidedByAgent = Interlocked.Read(ref _agent),
        agentFallbacks = Interlocked.Read(ref _fallback),
        duplicatesIgnored = Interlocked.Read(ref _duplicates),
    };
}

/// <summary>
/// Consome payment.requested. Regras resolvem as faixas baixa e alta; a faixa intermediária vai para o agente de IA.
/// Se o agente falhar (timeout, guardrail), cai para regra conservadora: o pagamento nunca fica parado.
/// </summary>
public sealed class FraudConsumer(
    RabbitBus bus, NpgsqlDataSource db, FraudAnalystAgent agent, FraudStats stats, ILogger<FraudConsumer> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Db.WaitUntilReadyAsync(db, log, stoppingToken);
        await bus.ConsumeAsync("fraud.payment-requested", 4, HandleAsync, stoppingToken);
    }

    private async Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<PaymentRequested>(message.Body, JsonDefaults.Options);
        if (evt is null || evt.PaymentId == Guid.Empty || evt.Amount <= 0 || string.IsNullOrEmpty(evt.CustomerId))
        {
            throw new PoisonMessageException("payment.requested inválido");
        }

        var watch = Stopwatch.StartNew();
        var profile = await FraudData.LoadProfileAsync(db, evt.CustomerId, ct);
        var velocity = await FraudData.LoadVelocityAsync(db, evt.CustomerId, 10, evt.PaymentId, ct);
        var risk = RiskEngine.Assess(evt, profile, velocity);
        var decision = risk.Band switch
        {
            RiskBand.Low => new Decision(true, risk.Score, "low", "rules", "risco baixo", [], null),
            RiskBand.High => new Decision(false, risk.Score, "high", "rules", $"risco alto: {string.Join(", ", risk.Signals)}", [], null),
            _ => await ReviewWithAgentAsync(evt, risk, ct),
        };

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (!await TryMarkProcessedAsync(conn, tx, "fraud", message.MessageId, ct))
        {
            stats.Duplicate();
            await tx.RollbackAsync(ct);
            return;
        }

        await using (var history = new NpgsqlCommand(
            "insert into fraud.history(payment_id, customer_id, amount) values (@p, @c, @a) on conflict do nothing", conn, tx))
        {
            history.Parameters.Add(P("p", NpgsqlDbType.Uuid, evt.PaymentId));
            history.Parameters.Add(P("c", NpgsqlDbType.Text, evt.CustomerId));
            history.Parameters.Add(P("a", NpgsqlDbType.Numeric, evt.Amount));
            await history.ExecuteNonQueryAsync(ct);
        }

        await using (var insert = new NpgsqlCommand(
            """
            insert into fraud.decisions(payment_id, score, band, outcome, decided_by, rationale, policy_refs, signals,
                                        agent_steps, tool_calls, input_tokens, output_tokens, latency_ms)
            values (@p, @score, @band, @outcome, @by, @rationale, @refs, @signals, @steps, @tools, @tin, @tout, @ms)
            on conflict (payment_id) do nothing
            """, conn, tx))
        {
            insert.Parameters.Add(P("p", NpgsqlDbType.Uuid, evt.PaymentId));
            insert.Parameters.Add(P("score", NpgsqlDbType.Integer, decision.Score));
            insert.Parameters.Add(P("band", NpgsqlDbType.Text, decision.Band));
            insert.Parameters.Add(P("outcome", NpgsqlDbType.Text, decision.Approved ? "approve" : "reject"));
            insert.Parameters.Add(P("by", NpgsqlDbType.Text, decision.DecidedBy));
            insert.Parameters.Add(P("rationale", NpgsqlDbType.Text, decision.Rationale));
            insert.Parameters.Add(P("refs", NpgsqlDbType.Array | NpgsqlDbType.Text, decision.PolicyRefs));
            insert.Parameters.Add(P("signals", NpgsqlDbType.Array | NpgsqlDbType.Text, risk.Signals.ToArray()));
            insert.Parameters.Add(P("steps", NpgsqlDbType.Integer, decision.Agent?.Steps ?? 0));
            insert.Parameters.Add(P("tools", NpgsqlDbType.Integer, decision.Agent?.ToolCalls ?? 0));
            insert.Parameters.Add(P("tin", NpgsqlDbType.Integer, decision.Agent?.InputTokens ?? 0));
            insert.Parameters.Add(P("tout", NpgsqlDbType.Integer, decision.Agent?.OutputTokens ?? 0));
            insert.Parameters.Add(P("ms", NpgsqlDbType.Integer, (int)watch.ElapsedMilliseconds));
            await insert.ExecuteNonQueryAsync(ct);
        }

        if (decision.Approved)
        {
            await EnqueueAsync(conn, tx, "fraud", Topics.PaymentApproved, new PaymentApproved(
                evt.PaymentId, evt.CustomerId, evt.MerchantId, evt.Amount, evt.Currency, decision.Score, decision.DecidedBy, decision.Rationale), ct);
        }
        else
        {
            await EnqueueAsync(conn, tx, "fraud", Topics.PaymentRejected, new PaymentRejected(
                evt.PaymentId, decision.Score, decision.DecidedBy, decision.Rationale, decision.PolicyRefs), ct);
        }

        await tx.CommitAsync(ct);
    }

    private async Task<Decision> ReviewWithAgentAsync(PaymentRequested evt, RiskAssessment risk, CancellationToken ct)
    {
        // o caso vai sem dados pessoais: só identificadores e sinais (LGPD)
        var caseFile = new JsonObject
        {
            ["payment_id"] = evt.PaymentId.ToString(),
            ["customer_id"] = evt.CustomerId,
            ["amount"] = evt.Amount,
            ["currency"] = evt.Currency,
            ["country"] = evt.Country,
            ["risk_score"] = risk.Score,
            ["signals"] = new JsonArray(risk.Signals.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        };

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await agent.ReviewAsync(caseFile, timeout.Token);
            stats.Agent();
            return new Decision(result.Decision == "approve", risk.Score, "medium", $"ai-agent:{agent.Model}", result.Rationale, result.PolicyRefs, result);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            stats.Fallback();
            log.LogWarning("Agente indisponível para {Payment}: {Error}. Usando regra conservadora.", evt.PaymentId, e.Message);
            var approve = risk.Score < 60;
            return new Decision(approve, risk.Score, "medium", "rules-fallback", $"fallback: {e.GetType().Name}", [], null);
        }
    }
}
