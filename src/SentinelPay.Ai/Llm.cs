using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace SentinelPay.Ai;

public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

public sealed record ChatMessage(
    string Role,
    string? Content,
    IReadOnlyList<ToolCall>? ToolCalls = null,
    string? ToolCallId = null)
{
    public static ChatMessage SystemMsg(string content) => new("system", content);

    public static ChatMessage User(string content) => new("user", content);

    public static ChatMessage Assistant(string? content, IReadOnlyList<ToolCall>? calls) => new("assistant", content, calls);

    public static ChatMessage Tool(string toolCallId, string content) => new("tool", content, null, toolCallId);
}

public sealed record ToolSpec(string Name, string Description, JsonObject InputSchema);

public sealed record LlmResponse(string? Content, IReadOnlyList<ToolCall> ToolCalls, int InputTokens, int OutputTokens);

public interface ILlmClient
{
    string Model { get; }

    Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken ct);
}

/// <summary>Executa ferramentas descobertas via MCP (ou em memória nos testes).</summary>
public interface IToolExecutor
{
    Task<IReadOnlyList<ToolSpec>> ListToolsAsync(CancellationToken ct);

    Task<string> CallToolAsync(string name, string argumentsJson, CancellationToken ct);
}

/// <summary>
/// Cliente para qualquer endpoint compatível com a API Chat Completions
/// (gateways para Amazon Bedrock, Azure OpenAI, Ollama, vLLM...).
/// </summary>
public sealed class OpenAiCompatibleClient(HttpClient http, string model, string? apiKey) : ILlmClient
{
    public string Model => model;

    public async Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["messages"] = new JsonArray(messages.Select(ToJson).ToArray()),
        };

        if (tools.Count > 0)
        {
            body["tools"] = new JsonArray(tools.Select(t => (JsonNode?)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = t.InputSchema.DeepClone(),
                },
            }).ToArray());
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))
            ?? throw new InvalidOperationException("resposta vazia do LLM");

        var message = json["choices"]?[0]?["message"] ?? throw new InvalidOperationException("resposta sem choices");
        var calls = new List<ToolCall>();
        if (message["tool_calls"] is JsonArray array)
        {
            foreach (var call in array)
            {
                calls.Add(new ToolCall(
                    call!["id"]!.GetValue<string>(),
                    call["function"]!["name"]!.GetValue<string>(),
                    call["function"]!["arguments"]!.GetValue<string>()));
            }
        }

        var usage = json["usage"];
        return new LlmResponse(
            message["content"]?.GetValue<string>(),
            calls,
            usage?["prompt_tokens"]?.GetValue<int>() ?? 0,
            usage?["completion_tokens"]?.GetValue<int>() ?? 0);
    }

    private static JsonNode? ToJson(ChatMessage m)
    {
        var node = new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
        if (m.ToolCalls is { Count: > 0 })
        {
            node["tool_calls"] = new JsonArray(m.ToolCalls.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.ArgumentsJson },
            }).ToArray());
        }

        if (m.ToolCallId is not null)
        {
            node["tool_call_id"] = m.ToolCallId;
        }

        return node;
    }
}
