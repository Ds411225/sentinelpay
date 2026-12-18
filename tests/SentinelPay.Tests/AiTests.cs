using System.Text.Json.Nodes;
using SentinelPay.Ai;
using SentinelPay.Ai.Mcp;
using SentinelPay.Ai.Rag;

namespace SentinelPay.Tests;

internal sealed class FakeProfileTool(JsonObject? profile) : IMcpTool
{
    public string Name => "get_customer_profile";

    public string Description => "perfil";

    public JsonObject InputSchema => new() { ["type"] = "object" };

    public Task<JsonNode> InvokeAsync(JsonObject arguments, CancellationToken ct) =>
        profile is null
            ? throw new ArgumentException("cliente não encontrado")
            : Task.FromResult<JsonNode>(profile.DeepClone());
}

internal sealed class FakeActivityTool(int count) : IMcpTool
{
    public string Name => "get_recent_activity";

    public string Description => "atividade";

    public JsonObject InputSchema => new() { ["type"] = "object" };

    public Task<JsonNode> InvokeAsync(JsonObject arguments, CancellationToken ct) =>
        Task.FromResult<JsonNode>(new JsonObject { ["count"] = count, ["sum"] = 100 * count });
}

internal sealed class CannedLlm(params LlmResponse[] responses) : ILlmClient
{
    private int _next;

    public string Model => "canned";

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken ct) =>
        Task.FromResult(responses[Math.Min(_next++, responses.Length - 1)]);
}

public class PolicyIndexTests
{
    internal static readonly PolicyIndex Index = PolicyIndex.FromDirectory(Path.Combine(AppContext.BaseDirectory, "policies"));

    [Fact]
    public void Parses_one_chunk_per_policy() => Assert.Equal(8, Index.Count);

    [Theory]
    [InlineData("cliente desconhecido sem cadastro", "FP-006")]
    [InlineData("muitas transações em pouco tempo velocidade", "FP-003")]
    [InlineData("conta nova valor acima da média", "FP-004")]
    public void Finds_the_right_policy_first(string query, string expected) =>
        Assert.Equal(expected, Index.Search(query, 3)[0].Id);

    [Fact]
    public void Foreign_device_query_retrieves_rule_and_travel_exception()
    {
        var ids = Index.Search("compra em país diferente do país de origem histórico de viagem dispositivo novo", 4).Select(h => h.Id).ToList();
        Assert.Contains("FP-001", ids);
        Assert.Contains("FP-002", ids);
    }

    [Fact]
    public void Tokenizer_removes_accents_and_stop_words() =>
        Assert.Equal(new[] { "transacoe", "pais", "diferente" }, PolicyIndex.Tokenize("Transações em país diferente"));
}

public class FraudAnalystAgentTests
{
    private static JsonObject Profile(params string[] travel) => new()
    {
        ["customer_id"] = "c-001",
        ["home_country"] = "BR",
        ["avg_ticket"] = 300,
        ["account_age_days"] = 400,
        ["known_devices_count"] = 1,
        ["travel_countries"] = new JsonArray(travel.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
    };

    private static JsonObject Case(string country = "PT", decimal amount = 400m, params string[] signals) => new()
    {
        ["payment_id"] = Guid.NewGuid().ToString(),
        ["customer_id"] = "c-001",
        ["amount"] = amount,
        ["currency"] = "BRL",
        ["country"] = country,
        ["risk_score"] = 45,
        ["signals"] = new JsonArray((signals.Length == 0 ? new[] { "foreign_country", "new_device" } : signals)
            .Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
    };

    private static FraudAnalystAgent Agent(JsonObject? profile, int recent = 0, ILlmClient? llm = null) =>
        new(llm ?? new ScriptedLlmClient(), new InProcessMcpExecutor(new McpServer(
            [new FakeProfileTool(profile), new FakeActivityTool(recent), new SearchFraudPolicyTool(PolicyIndexTests.Index)],
            "test", "1.0")));

    [Fact]
    public async Task Approves_known_travel_destination_citing_FP002()
    {
        var decision = await Agent(Profile("PT", "US")).ReviewAsync(Case("PT"), CancellationToken.None);
        Assert.Equal("approve", decision.Decision);
        Assert.Equal(new[] { "FP-002" }, decision.PolicyRefs);
        Assert.Equal(3, decision.ToolCalls);
        Assert.True(decision.InputTokens > 0);
    }

    [Fact]
    public async Task Rejects_foreign_country_with_new_device_citing_FP001()
    {
        var decision = await Agent(Profile()).ReviewAsync(Case("US"), CancellationToken.None);
        Assert.Equal("reject", decision.Decision);
        Assert.Equal(new[] { "FP-001" }, decision.PolicyRefs);
    }

    [Fact]
    public async Task Rejects_unknown_customer_citing_FP006()
    {
        var decision = await Agent(null).ReviewAsync(Case("BR", 100m, "unknown_customer"), CancellationToken.None);
        Assert.Equal("reject", decision.Decision);
        Assert.Equal(new[] { "FP-006" }, decision.PolicyRefs);
    }

    [Fact]
    public async Task Rejects_high_velocity_citing_FP003()
    {
        var decision = await Agent(Profile(), recent: 6).ReviewAsync(Case("BR", 100m, "high_velocity"), CancellationToken.None);
        Assert.Equal("reject", decision.Decision);
        Assert.Equal(new[] { "FP-003" }, decision.PolicyRefs);
    }

    [Fact]
    public async Task Guardrail_blocks_hallucinated_policy()
    {
        var invented = new LlmResponse("""{"decision":"approve","rationale":"ok","policy_refs":["FP-999"]}""", [], 10, 10);
        var agent = Agent(Profile(), llm: new CannedLlm(invented));
        var error = await Assert.ThrowsAsync<AgentGuardrailException>(() => agent.ReviewAsync(Case(), CancellationToken.None));
        Assert.Contains("FP-999", error.Message);
    }

    [Fact]
    public async Task Guardrail_stops_endless_tool_loops()
    {
        var loop = new LlmResponse(null, [new ToolCall("1", "get_recent_activity", """{"customer_id":"c-001"}""")], 10, 10);
        var agent = Agent(Profile(), llm: new CannedLlm(loop));
        await Assert.ThrowsAsync<AgentGuardrailException>(() => agent.ReviewAsync(Case(), CancellationToken.None));
    }

    [Fact]
    public void Decision_parser_accepts_fenced_json()
    {
        var ok = FraudAnalystAgent.TryParseDecision(
            "```json\n{\"decision\":\"reject\",\"rationale\":\"x\",\"policy_refs\":[\"FP-001\"]}\n```",
            new HashSet<string> { "FP-001" }, out var decision, out _);
        Assert.True(ok);
        Assert.Equal("reject", decision.Decision);
    }
}

public class McpServerTests
{
    private static readonly McpServer Server = new(
        [new FakeProfileTool(null), new SearchFraudPolicyTool(PolicyIndexTests.Index)], "test", "1.0");

    private static Task<JsonObject?> Send(string method, JsonObject? parameters = null, bool notification = false)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (!notification)
        {
            request["id"] = 7;
        }

        if (parameters is not null)
        {
            request["params"] = parameters;
        }

        return Server.HandleAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task Initialize_returns_protocol_and_capabilities()
    {
        var response = await Send("initialize");
        Assert.Equal(McpProtocol.Version, response!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(response["result"]!["capabilities"]!["tools"]);
        Assert.Equal(7, response["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task Lists_tools_with_schemas()
    {
        var tools = (await Send("tools/list"))!["result"]!["tools"]!.AsArray();
        Assert.Equal(2, tools.Count);
        Assert.All(tools, t => Assert.NotNull(t!["inputSchema"]));
    }

    [Fact]
    public async Task Tool_errors_are_returned_as_isError_results()
    {
        var response = await Send("tools/call", new JsonObject { ["name"] = "get_customer_profile", ["arguments"] = new JsonObject() });
        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Invalid_arguments_are_reported_to_the_model()
    {
        var response = await Send("tools/call", new JsonObject { ["name"] = "search_fraud_policy", ["arguments"] = new JsonObject() });
        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("query", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unknown_tool_and_method_are_protocol_errors()
    {
        Assert.Equal(-32602, (await Send("tools/call", new JsonObject { ["name"] = "rm_rf" }))!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32601, (await Send("resources/list"))!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Notifications_get_no_response() =>
        Assert.Null(await Send("notifications/initialized", notification: true));
}
