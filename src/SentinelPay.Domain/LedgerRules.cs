namespace SentinelPay.Domain;

public sealed record Posting(string AccountId, decimal Amount);

/// <summary>Partidas dobradas: todo lançamento soma zero.</summary>
public static class LedgerRules
{
    public const decimal FeeRate = 0.0199m;
    public const string FeeAccount = "revenue:fees";

    public static IReadOnlyList<Posting> ForPayment(string customerId, string merchantId, decimal amount)
    {
        if (amount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "valor deve ser positivo");
        }

        var fee = Math.Round(amount * FeeRate, 2, MidpointRounding.ToEven);
        Posting[] postings =
        [
            new($"customer:{customerId}", -amount),
            new($"merchant:{merchantId}", amount - fee),
            new(FeeAccount, fee),
        ];

        // ordem estável de contas evita deadlock entre transações concorrentes
        return postings.OrderBy(x => x.AccountId, StringComparer.Ordinal).ToArray();
    }
}
