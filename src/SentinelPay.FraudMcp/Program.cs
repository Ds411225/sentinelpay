using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using SentinelPay.Ai.Mcp;
using SentinelPay.Ai.Rag;
using SentinelPay.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

var dataSource = new NpgsqlDataSourceBuilder(Env.Get("PG_CONNECTION")).Build();
var policies = PolicyIndex.FromDirectory(Path.Combine(AppContext.BaseDirectory, "policies"));
var server = new McpServer(
    [new CustomerProfileTool(dataSource), new RecentActivityTool(dataSource), new SearchFraudPolicyTool(policies)],
    "sentinelpay-fraud-tools",
    "1.0.0");
var token = Env.Optional("MCP_TOKEN");

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "fraud-mcp", policies = policies.Count, tools = server.ToolNames }));

// Transporte Streamable HTTP do MCP (respostas JSON, sem streaming)
app.MapPost("/mcp", async (HttpContext ctx) =>
{
    if (token is not null && ctx.Request.Headers.Authorization != $"Bearer {token}")
    {
        return Results.Unauthorized();
    }

    // proteção contra DNS rebinding: este servidor só atende chamadas servidor-a-servidor
    if (!string.IsNullOrEmpty(ctx.Request.Headers.Origin))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    JsonObject? request;
    try
    {
        request = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject;
    }
    catch (JsonException)
    {
        return Results.Json(McpServer.Error(null, -32700, "JSON inválido"), statusCode: 400);
    }

    if (request is null)
    {
        return Results.Json(McpServer.Error(null, -32600, "requisição inválida"), statusCode: 400);
    }

    var response = await server.HandleAsync(request, ctx.RequestAborted);
    if (request["method"]?.GetValue<string>() == "initialize")
    {
        ctx.Response.Headers["Mcp-Session-Id"] = Guid.NewGuid().ToString("N");
    }

    return response is null ? Results.Accepted() : Results.Text(response.ToJsonString(), "application/json");
});
app.MapGet("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
app.Run();

public sealed class CustomerProfileTool(NpgsqlDataSource db) : IMcpTool
{
    public string Name => "get_customer_profile";

    public string Description => "Perfil antifraude do cliente: país de origem, ticket médio, idade da conta, quantidade de dispositivos conhecidos e países de viagem recentes. Sem dados pessoais.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { ["customer_id"] = new JsonObject { ["type"] = "string" } },
        ["required"] = new JsonArray(JsonValue.Create("customer_id")),
    };

    public async Task<JsonNode> InvokeAsync(JsonObject arguments, CancellationToken ct)
    {
        var customerId = Args.RequiredString(arguments, "customer_id", 40);
        var profile = await FraudData.LoadProfileAsync(db, customerId, ct)
            ?? throw new ArgumentException($"cliente {customerId} não encontrado");
        return new JsonObject
        {
            ["customer_id"] = profile.CustomerId,
            ["home_country"] = profile.HomeCountry,
            ["avg_ticket"] = profile.AvgTicket,
            ["account_age_days"] = profile.AccountAgeDays,
            ["known_devices_count"] = profile.KnownDevices.Length,
            ["travel_countries"] = new JsonArray(profile.TravelCountries.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
        };
    }
}

public sealed class RecentActivityTool(NpgsqlDataSource db) : IMcpTool
{
    public string Name => "get_recent_activity";

    public string Description => "Quantidade e soma das transações do cliente nos últimos N minutos (velocidade).";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["customer_id"] = new JsonObject { ["type"] = "string" },
            ["minutes"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 1440 },
        },
        ["required"] = new JsonArray(JsonValue.Create("customer_id")),
    };

    public async Task<JsonNode> InvokeAsync(JsonObject arguments, CancellationToken ct)
    {
        var customerId = Args.RequiredString(arguments, "customer_id", 40);
        var minutes = Args.Int(arguments, "minutes", 10, 1, 1440);
        var velocity = await FraudData.LoadVelocityAsync(db, customerId, minutes, null, ct);
        return new JsonObject
        {
            ["customer_id"] = customerId,
            ["minutes"] = minutes,
            ["count"] = velocity.CountLast10Min,
            ["sum"] = velocity.SumLast10Min,
        };
    }
}
