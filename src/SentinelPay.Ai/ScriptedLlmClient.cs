using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SentinelPay.Ai;

/// <summary>
/// "Modelo" determinístico que segue o mesmo protocolo de tool calling de um LLM real.
/// Serve para CI e testes de ponta a ponta reproduzíveis, sem chave de API e sem custo.
/// Em produção, troque por <see cref="OpenAiCompatibleClient"/> (variável LLM_BASE_URL).
/// </summary>
public sealed class ScriptedLlmClient : ILlmClient
{
    private static readonly Dictionary<string, string> SignalPhrases = new(StringComparer.Ordinal)
    {
        ["unknown_customer"] = "cliente desconhecido sem cadastro",
        ["foreign_country"] = "compra em país diferente do país de origem histórico de viagem",
        ["new_device"] = "dispositivo novo",
        ["amount_5x_avg"] = "valor muito acima da média",
        ["amount_2x_avg"] = "valor acima da média",
        ["new_account"] = "conta nova",
        ["high_velocity"] = "muitas transações em pouco tempo velocidade",
        ["high_value"] = "alto valor",
    };

    private int _callSeq;

    public string Model => "scripted-analyst-v1";

    public Task<LlmResponse> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken ct)
    {
        var caseFile = JsonNode.Parse(messages.First(m => m.Role == "user").Content!)!.AsObject();
        var customerId = caseFile["customer_id"]!.GetValue<string>();
        var signals = (caseFile["signals"] as JsonArray)?.Select(s => s!.GetValue<string>()).ToArray() ?? [];
        var tokensIn = messages.Sum(m => (m.Content?.Length ?? 0) / 4) + 50;

        var callNames = messages
            .Where(m => m.ToolCalls is not null)
            .SelectMany(m => m.ToolCalls!)
            .ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        var results = messages
            .Where(m => m.Role == "tool" && m.ToolCallId is not null && callNames.ContainsKey(m.ToolCallId))
            .ToDictionary(m => callNames[m.ToolCallId!], m => m.Content ?? "{}", StringComparer.Ordinal);

        if (!results.ContainsKey("get_customer_profile"))
        {
            return Reply(tokensIn,
                Call("get_customer_profile", new JsonObject { ["customer_id"] = customerId }),
                Call("get_recent_activity", new JsonObject { ["customer_id"] = customerId, ["minutes"] = 10 }));
        }

        if (!results.ContainsKey("search_fraud_policy"))
        {
            var query = string.Join(" ", signals.Select(s => SignalPhrases.GetValueOrDefault(s, s)));
            return Reply(tokensIn, Call("search_fraud_policy", new JsonObject { ["query"] = query, ["top_k"] = 4 }));
        }

        var decision = Decide(caseFile, signals, results);
        var retrieved = PolicyIds(results["search_fraud_policy"]);
        var cite = retrieved.Contains(decision.Policy) ? decision.Policy : retrieved.FirstOrDefault() ?? decision.Policy;
        var answer = new JsonObject
        {
            ["decision"] = decision.Verdict,
            ["rationale"] = decision.Rationale,
            ["policy_refs"] = new JsonArray(JsonValue.Create(cite)),
        };
        return Task.FromResult(new LlmResponse(answer.ToJsonString(), [], tokensIn, 60));
    }

    private static (string Verdict, string Policy, string Rationale) Decide(
        JsonObject caseFile, string[] signals, Dictionary<string, string> results)
    {
        var profile = JsonNode.Parse(results["get_customer_profile"]) as JsonObject ?? new JsonObject();
        if (profile.ContainsKey("error"))
        {
            return ("reject", "FP-006", "Cliente sem cadastro na base: não há histórico para validar a transação.");
        }

        var activity = JsonNode.Parse(results.GetValueOrDefault("get_recent_activity", "{}")) as JsonObject ?? new JsonObject();
        var recent = activity["count"]?.GetValue<int>() ?? 0;
        if (recent >= 5)
        {
            return ("reject", "FP-003", $"{recent} transações nos últimos 10 minutos, acima do limite de velocidade.");
        }

        var amount = caseFile["amount"]!.GetValue<decimal>();
        var avg = profile["avg_ticket"]?.GetValue<decimal>() ?? 0m;
        var country = caseFile["country"]!.GetValue<string>();
        var travel = (profile["travel_countries"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToHashSet() ?? [];

        if (signals.Contains("foreign_country"))
        {
            if (travel.Contains(country) && amount <= avg * 3)
            {
                return ("approve", "FP-002",
                    $"País {country} está no histórico de viagens recentes do cliente e o valor está dentro de 3x o ticket médio.");
            }

            if (signals.Contains("new_device"))
            {
                return ("reject", "FP-001",
                    $"Compra em {country}, fora do país de origem e sem histórico de viagem, a partir de dispositivo novo.");
            }
        }

        if (signals.Contains("new_account") && amount > avg * 2)
        {
            return ("reject", "FP-004", "Conta nova com valor acima de 2x o ticket médio.");
        }

        return ("approve", "FP-008",
            $"Sinais isolados sem padrão de fraude; valor {amount.ToString("F2", CultureInfo.InvariantCulture)} compatível com o perfil.");
    }

    private static List<string> PolicyIds(string searchResult)
    {
        try
        {
            return (JsonNode.Parse(searchResult)?["results"] as JsonArray)?
                .Select(r => r?["id"]?.GetValue<string>() ?? "")
                .Where(id => id.Length > 0)
                .ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private ToolCall Call(string name, JsonObject args) =>
        new($"call_{Interlocked.Increment(ref _callSeq)}", name, args.ToJsonString());

    private static Task<LlmResponse> Reply(int tokensIn, params ToolCall[] calls) =>
        Task.FromResult(new LlmResponse(null, calls, tokensIn, 30 * calls.Length));
}
