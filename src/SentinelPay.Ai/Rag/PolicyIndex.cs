using System.Text;
using System.Text.Json.Nodes;
using SentinelPay.Ai.Mcp;

namespace SentinelPay.Ai.Rag;

public sealed record PolicyChunk(string Id, string Title, string Text);

public sealed record SearchHit(string Id, string Title, string Text, double Score);

/// <summary>
/// Busca híbrida sobre as políticas de fraude: BM25 (lexical) + vetores densos (feature hashing de
/// unigramas e bigramas), fundidos por Reciprocal Rank Fusion e reordenados por cobertura dos termos da consulta.
/// Sem dependências externas; o mesmo contrato aceita um banco vetorial (OpenSearch, pgvector) em produção.
/// </summary>
public sealed class PolicyIndex
{
    private const int Dimensions = 512;
    private const int RrfK = 60;

    private static readonly HashSet<string> StopWords =
    [
        "a", "o", "e", "de", "da", "do", "das", "dos", "em", "no", "na", "nos", "nas", "um", "uma", "para",
        "por", "com", "sem", "que", "se", "ao", "aos", "as", "os", "ou", "mais", "menos", "ser", "deve",
        "quando", "como", "sua", "seu", "esta", "este", "isso", "entre", "ate", "sobre",
    ];

    private readonly List<PolicyChunk> _docs;
    private readonly List<string[]> _tokens;
    private readonly List<float[]> _vectors;
    private readonly Dictionary<string, int> _documentFrequency = new(StringComparer.Ordinal);
    private readonly double _avgLength;

    public PolicyIndex(IEnumerable<PolicyChunk> docs)
    {
        _docs = docs.ToList();
        _tokens = _docs.Select(d => Tokenize($"{d.Title} {d.Text}")).ToList();
        foreach (var tokens in _tokens)
        {
            foreach (var term in tokens.Distinct())
            {
                _documentFrequency[term] = _documentFrequency.GetValueOrDefault(term) + 1;
            }
        }

        _avgLength = _tokens.Count == 0 ? 1 : _tokens.Average(t => t.Length);
        _vectors = _tokens.Select(Embed).ToList();
    }

    public int Count => _docs.Count;

    public static PolicyIndex FromDirectory(string directory) =>
        new(Directory.EnumerateFiles(directory, "*.md").OrderBy(f => f, StringComparer.Ordinal)
            .SelectMany(f => ParseMarkdown(File.ReadAllText(f))));

    /// <summary>Cada seção "## FP-xxx: título" vira um chunk.</summary>
    public static IEnumerable<PolicyChunk> ParseMarkdown(string markdown)
    {
        string? id = null, title = null;
        var body = new StringBuilder();
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (id is not null)
                {
                    yield return new PolicyChunk(id, title!, body.ToString().Trim());
                }

                var header = line[3..].Trim();
                var separator = header.IndexOf(':');
                id = separator > 0 ? header[..separator].Trim() : header;
                title = separator > 0 ? header[(separator + 1)..].Trim() : header;
                body.Clear();
            }
            else if (id is not null)
            {
                body.AppendLine(line);
            }
        }

        if (id is not null)
        {
            yield return new PolicyChunk(id, title!, body.ToString().Trim());
        }
    }

    public IReadOnlyList<SearchHit> Search(string query, int topK = 3)
    {
        var queryTokens = Tokenize(query);
        if (queryTokens.Length == 0 || _docs.Count == 0)
        {
            return [];
        }

        var lexical = Enumerable.Range(0, _docs.Count)
            .Select(i => (Index: i, Score: Bm25(queryTokens, i)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ToList();

        var queryVector = Embed(queryTokens);
        var dense = Enumerable.Range(0, _docs.Count)
            .Select(i => (Index: i, Score: Cosine(queryVector, _vectors[i])))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ToList();

        var fused = new Dictionary<int, double>();
        for (var rank = 0; rank < lexical.Count; rank++)
        {
            fused[lexical[rank].Index] = fused.GetValueOrDefault(lexical[rank].Index) + 1.0 / (RrfK + rank + 1);
        }

        for (var rank = 0; rank < dense.Count; rank++)
        {
            fused[dense[rank].Index] = fused.GetValueOrDefault(dense[rank].Index) + 1.0 / (RrfK + rank + 1);
        }

        // reranking: RRF normalizado + fração dos termos da consulta presentes no documento
        var maxFused = 2.0 / (RrfK + 1);
        var querySet = queryTokens.ToHashSet(StringComparer.Ordinal);
        return fused
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv =>
            {
                var docTerms = _tokens[kv.Key].ToHashSet(StringComparer.Ordinal);
                var coverage = querySet.Count(docTerms.Contains) / (double)querySet.Count;
                return (Index: kv.Key, Score: (0.5 * kv.Value / maxFused) + (0.5 * coverage));
            })
            .OrderByDescending(x => x.Score)
            .Take(Math.Max(1, topK))
            .Select(x => new SearchHit(_docs[x.Index].Id, _docs[x.Index].Title, _docs[x.Index].Text, Math.Round(x.Score, 4)))
            .ToList();
    }

    public static string[] Tokenize(string text)
    {
        // remoção de acentos por tabela: funciona também com InvariantGlobalization (sem ICU)
        var clean = new StringBuilder(text.Length);
        foreach (var raw in text.ToLowerInvariant())
        {
            var ch = FoldAccent(raw);
            clean.Append(char.IsLetterOrDigit(ch) || ch == '-' ? ch : ' ');
        }

        return clean.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('-'))
            .Where(t => t.Length > 1 && !StopWords.Contains(t))
            .Select(Stem)
            .ToArray();
    }

    private static char FoldAccent(char ch) => ch switch
    {
        'á' or 'à' or 'â' or 'ã' or 'ä' => 'a',
        'é' or 'è' or 'ê' or 'ë' => 'e',
        'í' or 'ì' or 'î' or 'ï' => 'i',
        'ó' or 'ò' or 'ô' or 'õ' or 'ö' => 'o',
        'ú' or 'ù' or 'û' or 'ü' => 'u',
        'ç' => 'c',
        'ñ' => 'n',
        _ => ch,
    };

    // stemming leve para plural em português
    private static string Stem(string token) =>
        token.Length > 4 && token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal) ? token[..^1] : token;

    private double Bm25(string[] query, int docIndex)
    {
        const double k1 = 1.2, b = 0.75;
        var doc = _tokens[docIndex];
        var score = 0.0;
        foreach (var term in query.Distinct())
        {
            var tf = doc.Count(t => t == term);
            if (tf == 0)
            {
                continue;
            }

            var df = _documentFrequency.GetValueOrDefault(term);
            var idf = Math.Log(1 + ((_docs.Count - df + 0.5) / (df + 0.5)));
            score += idf * (tf * (k1 + 1)) / (tf + (k1 * (1 - b + (b * doc.Length / _avgLength))));
        }

        return score;
    }

    private static float[] Embed(string[] tokens)
    {
        var vector = new float[Dimensions];
        void AddFeature(string feature, float weight)
        {
            var hash = Fnv1a(feature);
            var sign = (hash & 1) == 0 ? 1f : -1f;
            vector[(int)((hash >> 1) % Dimensions)] += sign * weight;
        }

        for (var i = 0; i < tokens.Length; i++)
        {
            AddFeature(tokens[i], 1f);
            if (i + 1 < tokens.Length)
            {
                AddFeature($"{tokens[i]}_{tokens[i + 1]}", 0.5f);
            }
        }

        var norm = Math.Sqrt(vector.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] = (float)(vector[i] / norm);
            }
        }

        return vector;
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
        }

        return dot;
    }

    private static uint Fnv1a(string text)
    {
        var hash = 2166136261u;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= 16777619u;
        }

        return hash;
    }
}

/// <summary>Ferramenta MCP de RAG sobre as políticas.</summary>
public sealed class SearchFraudPolicyTool(PolicyIndex index) : IMcpTool
{
    public string Name => "search_fraud_policy";

    public string Description => "Busca híbrida (BM25 + vetorial + rerank) nas políticas de prevenção a fraude. Retorna id, título e texto.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Descrição da situação em linguagem natural" },
            ["top_k"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 5 },
        },
        ["required"] = new JsonArray(JsonValue.Create("query")),
    };

    public Task<JsonNode> InvokeAsync(JsonObject arguments, CancellationToken ct)
    {
        var query = Args.RequiredString(arguments, "query", 500);
        var topK = Args.Int(arguments, "top_k", 3, 1, 5);
        var hits = index.Search(query, topK);
        JsonNode result = new JsonObject
        {
            ["results"] = new JsonArray(hits.Select(h => (JsonNode?)new JsonObject
            {
                ["id"] = h.Id,
                ["title"] = h.Title,
                ["text"] = h.Text,
                ["score"] = h.Score,
            }).ToArray()),
        };
        return Task.FromResult(result);
    }
}
