using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace SentinelPay.Ai.Mcp;

/// <summary>Cliente MCP sobre Streamable HTTP (respostas JSON). Descobre as ferramentas uma vez e reaproveita a sessão.</summary>
public sealed class McpHttpClient(HttpClient http, string? token) : IToolExecutor
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private int _requestId;
    private string? _sessionId;
    private IReadOnlyList<ToolSpec>? _tools;

    public async Task<IReadOnlyList<ToolSpec>> ListToolsAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        return _tools!;
    }

    public async Task<string> CallToolAsync(string name, string argumentsJson, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        var arguments = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) as JsonObject ?? new JsonObject();
        var result = await RpcAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }, ct);
        return McpResults.ToText(result);
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_tools is not null)
        {
            return;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_tools is not null)
            {
                return;
            }

            await RpcAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = McpProtocol.Version,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "sentinelpay-fraud-agent", ["version"] = "1.0.0" },
            }, ct);
            await RpcAsync("notifications/initialized", null, ct, notification: true);
            var list = await RpcAsync("tools/list", null, ct);
            _tools = McpResults.ToSpecs(list);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<JsonNode> RpcAsync(string method, JsonObject? parameters, CancellationToken ct, bool notification = false)
    {
        var payload = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            payload["params"] = parameters;
        }

        if (!notification)
        {
            payload["id"] = Interlocked.Increment(ref _requestId);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", McpProtocol.Version);
        if (_sessionId is not null)
        {
            request.Headers.Add("Mcp-Session-Id", _sessionId);
        }

        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            _sessionId = values.First();
        }

        if (notification)
        {
            return new JsonObject();
        }

        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))
            ?? throw new InvalidOperationException($"MCP {method}: resposta vazia");
        if (body["error"] is JsonNode error)
        {
            throw new InvalidOperationException($"MCP {method}: {error["message"]}");
        }

        return body["result"] ?? throw new InvalidOperationException($"MCP {method}: sem result");
    }
}

/// <summary>Executa o servidor MCP no mesmo processo, pelo mesmo protocolo JSON-RPC. Usado nos testes.</summary>
public sealed class InProcessMcpExecutor(McpServer server) : IToolExecutor
{
    private int _id;

    public async Task<IReadOnlyList<ToolSpec>> ListToolsAsync(CancellationToken ct) =>
        McpResults.ToSpecs(await SendAsync("tools/list", null, ct));

    public async Task<string> CallToolAsync(string name, string argumentsJson, CancellationToken ct)
    {
        var arguments = JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject();
        return McpResults.ToText(await SendAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }, ct));
    }

    private async Task<JsonNode> SendAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _id), ["method"] = method };
        if (parameters is not null)
        {
            request["params"] = parameters;
        }

        var response = await server.HandleAsync(request, ct) ?? throw new InvalidOperationException("sem resposta");
        if (response["error"] is JsonNode error)
        {
            throw new InvalidOperationException(error["message"]?.ToString());
        }

        return response["result"]!;
    }
}

internal static class McpResults
{
    public static IReadOnlyList<ToolSpec> ToSpecs(JsonNode list) =>
        (list["tools"] as JsonArray ?? new JsonArray())
            .Select(t => new ToolSpec(
                t!["name"]!.GetValue<string>(),
                t["description"]?.GetValue<string>() ?? "",
                t["inputSchema"]?.DeepClone() as JsonObject ?? new JsonObject { ["type"] = "object" }))
            .ToList();

    public static string ToText(JsonNode result)
    {
        var text = string.Join("\n", (result["content"] as JsonArray ?? new JsonArray())
            .Select(c => c?["text"]?.GetValue<string>())
            .Where(t => t is not null));
        var isError = result["isError"]?.GetValue<bool>() ?? false;
        return isError ? new JsonObject { ["error"] = text }.ToJsonString() : text;
    }
}
