using System.Text.Json;
using System.Text.Json.Nodes;

namespace SentinelPay.Ai;

public sealed record AgentDecision(
    string Decision,
    string Rationale,
    string[] PolicyRefs,
    int Steps,
    int ToolCalls,
    int InputTokens,
    int OutputTokens);

public sealed class AgentGuardrailException(string message) : Exception(message);

/// <summary>
/// Agente analista de fraude: loop de tool calling sobre ferramentas MCP, com guardrails:
/// limite de passos, saída em JSON validado e citação obrigatória de políticas realmente recuperadas (anti-alucinação).
/// </summary>
public sealed class FraudAnalystAgent(ILlmClient llm, IToolExecutor tools, int maxSteps = 6)
{
    public const string SystemPrompt = """
        Você é um analista de prevenção a fraudes de uma instituição de pagamentos.
        Recebe um caso em JSON (sem dados pessoais, só identificadores) com os sinais de risco.
        1. Use get_customer_profile e get_recent_activity para levantar evidências.
        2. Use search_fraud_policy para encontrar as políticas aplicáveis.
        3. Responda SOMENTE com JSON: {"decision":"approve|reject","rationale":"...","policy_refs":["FP-xxx"]}.
        Cite apenas políticas retornadas pela busca. Na dúvida, siga a política mais restritiva.
        """;

    public string Model => llm.Model;

    public async Task<AgentDecision> ReviewAsync(JsonObject caseFile, CancellationToken ct)
    {
        var specs = await tools.ListToolsAsync(ct);
        var known = specs.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var messages = new List<ChatMessage>
        {
            ChatMessage.SystemMsg(SystemPrompt),
            ChatMessage.User(caseFile.ToJsonString()),
        };

        var retrievedPolicies = new HashSet<string>(StringComparer.Ordinal);
        int toolCalls = 0, tokensIn = 0, tokensOut = 0, repairs = 0;

        for (var step = 1; step <= maxSteps; step++)
        {
            var response = await llm.CompleteAsync(messages, specs, ct);
            tokensIn += response.InputTokens;
            tokensOut += response.OutputTokens;

            if (response.ToolCalls.Count > 0)
            {
                messages.Add(ChatMessage.Assistant(response.Content, response.ToolCalls));
                foreach (var call in response.ToolCalls)
                {
                    toolCalls++;
                    string result;
                    if (!known.Contains(call.Name))
                    {
                        result = new JsonObject { ["error"] = $"ferramenta desconhecida: {call.Name}" }.ToJsonString();
                    }
                    else
                    {
                        result = await tools.CallToolAsync(call.Name, call.ArgumentsJson, ct);
                        if (call.Name == "search_fraud_policy")
                        {
                            CollectPolicyIds(result, retrievedPolicies);
                        }
                    }

                    messages.Add(ChatMessage.Tool(call.Id, result));
                }

                continue;
            }

            if (TryParseDecision(response.Content, retrievedPolicies, out var decision, out var error))
            {
                return decision with { Steps = step, ToolCalls = toolCalls, InputTokens = tokensIn, OutputTokens = tokensOut };
            }

            if (++repairs > 1)
            {
                throw new AgentGuardrailException(error);
            }

            messages.Add(ChatMessage.Assistant(response.Content, null));
            messages.Add(ChatMessage.User($"Resposta inválida: {error}. Responda somente com o JSON pedido."));
        }

        throw new AgentGuardrailException($"limite de {maxSteps} passos atingido sem decisão");
    }

    public static bool TryParseDecision(string? content, IReadOnlySet<string> retrieved, out AgentDecision decision, out string error)
    {
        decision = new AgentDecision("", "", [], 0, 0, 0, 0);
        error = "";
        var text = (content ?? "").Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            text = text.Trim('`').Trim();
            if (text.StartsWith("json", StringComparison.OrdinalIgnoreCase))
            {
                text = text[4..];
            }
        }

        JsonObject? json;
        try
        {
            json = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is null)
        {
            error = "a resposta não é um objeto JSON";
            return false;
        }

        var verdict = json["decision"]?.GetValue<string>()?.ToLowerInvariant();
        if (verdict is not ("approve" or "reject"))
        {
            error = "decision deve ser approve ou reject";
            return false;
        }

        var rationale = json["rationale"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(rationale))
        {
            error = "rationale é obrigatório";
            return false;
        }

        var refs = (json["policy_refs"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToArray() ?? [];
        if (refs.Length == 0)
        {
            error = "policy_refs é obrigatório";
            return false;
        }

        var invented = refs.Where(r => !retrieved.Contains(r)).ToArray();
        if (invented.Length > 0)
        {
            error = $"policy_refs cita políticas não recuperadas pela busca: {string.Join(", ", invented)}";
            return false;
        }

        decision = new AgentDecision(verdict, rationale, refs, 0, 0, 0, 0);
        return true;
    }

    private static void CollectPolicyIds(string toolResult, HashSet<string> into)
    {
        try
        {
            if (JsonNode.Parse(toolResult)?["results"] is JsonArray results)
            {
                foreach (var r in results)
                {
                    if (r?["id"]?.GetValue<string>() is { } id)
                    {
                        into.Add(id);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // resultado não estruturado: nenhuma política conta como recuperada
        }
    }
}
