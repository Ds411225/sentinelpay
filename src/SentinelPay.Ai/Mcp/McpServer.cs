using System.Text.Json.Nodes;

namespace SentinelPay.Ai.Mcp;

public static class McpProtocol
{
    public const string Version = "2025-06-18";
}

/// <summary>Uma ferramenta exposta via MCP. ArgumentException vira resultado com isError=true.</summary>
public interface IMcpTool
{
    string Name { get; }

    string Description { get; }

    JsonObject InputSchema { get; }

    Task<JsonNode> InvokeAsync(JsonObject arguments, CancellationToken ct);
}

public sealed class McpError(int code, string message) : Exception(message)
{
    public int Code => code;
}

/// <summary>
/// Servidor MCP (JSON-RPC 2.0) independente de transporte:
/// initialize, ping, tools/list e tools/call. O transporte HTTP fica no serviço FraudMcp.
/// </summary>
public sealed class McpServer(IEnumerable<IMcpTool> tools, string name, string version)
{
    private readonly Dictionary<string, IMcpTool> _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public IReadOnlyCollection<string> ToolNames => _tools.Keys;

    /// <summary>Retorna null para notificações (mensagens sem id).</summary>
    public async Task<JsonObject?> HandleAsync(JsonObject request, CancellationToken ct)
    {
        var id = request["id"]?.DeepClone();
        if (id is null)
        {
            return null;
        }

        var method = request["method"]?.GetValue<string>();
        try
        {
            JsonNode result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = McpProtocol.Version,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = name, ["version"] = version },
                },
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject
                {
                    ["tools"] = new JsonArray(_tools.Values.Select(t => (JsonNode?)new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["inputSchema"] = t.InputSchema.DeepClone(),
                    }).ToArray()),
                },
                "tools/call" => await CallAsync(request["params"] as JsonObject, ct),
                _ => throw new McpError(-32601, $"método não encontrado: {method}"),
            };

            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (McpError e)
        {
            return Error(id, e.Code, e.Message);
        }
    }

    public static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private async Task<JsonNode> CallAsync(JsonObject? parameters, CancellationToken ct)
    {
        var toolName = parameters?["name"]?.GetValue<string>() ?? throw new McpError(-32602, "nome da ferramenta ausente");
        if (!_tools.TryGetValue(toolName, out var tool))
        {
            throw new McpError(-32602, $"ferramenta desconhecida: {toolName}");
        }

        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            var output = await tool.InvokeAsync(arguments, ct);
            return ToolResult(output.ToJsonString(), isError: false);
        }
        catch (ArgumentException e)
        {
            return ToolResult(e.Message, isError: true);
        }
    }

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };
}

/// <summary>Helpers para ler argumentos das ferramentas com validação.</summary>
public static class Args
{
    public static string RequiredString(JsonObject args, string key, int maxLength = 200)
    {
        var value = args[key]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
        {
            throw new ArgumentException($"argumento '{key}' é obrigatório (até {maxLength} caracteres)");
        }

        return value;
    }

    public static int Int(JsonObject args, string key, int fallback, int min, int max)
    {
        var value = args[key]?.GetValue<int>() ?? fallback;
        return Math.Clamp(value, min, max);
    }
}
