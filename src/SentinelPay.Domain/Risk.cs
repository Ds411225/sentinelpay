namespace SentinelPay.Domain;

public sealed record CustomerProfile(
    string CustomerId,
    string HomeCountry,
    decimal AvgTicket,
    int AccountAgeDays,
    string[] KnownDevices,
    string[] TravelCountries);

public sealed record Velocity(int CountLast10Min, decimal SumLast10Min);

public enum RiskBand
{
    Low,
    Medium,
    High,
}

public sealed record RiskAssessment(int Score, IReadOnlyList<string> Signals)
{
    public RiskBand Band => Score >= RiskEngine.RejectThreshold
        ? RiskBand.High
        : Score >= RiskEngine.ReviewThreshold ? RiskBand.Medium : RiskBand.Low;
}

/// <summary>
/// Regras determinísticas e baratas. Resolvem a maior parte do tráfego;
/// só a faixa intermediária (40-79) vai para o agente de IA.
/// </summary>
public static class RiskEngine
{
    public const int ReviewThreshold = 40;
    public const int RejectThreshold = 80;
    public const int VelocityLimit = 5;

    public static RiskAssessment Assess(PaymentRequested p, CustomerProfile? profile, Velocity velocity)
    {
        var score = 0;
        var signals = new List<string>();

        void Add(int points, string signal)
        {
            score += points;
            signals.Add(signal);
        }

        if (profile is null)
        {
            Add(60, "unknown_customer");
        }
        else
        {
            if (!string.Equals(p.Country, profile.HomeCountry, StringComparison.OrdinalIgnoreCase))
            {
                Add(25, "foreign_country");
            }

            if (!profile.KnownDevices.Contains(p.DeviceId, StringComparer.Ordinal))
            {
                Add(20, "new_device");
            }

            if (profile.AvgTicket > 0 && p.Amount > profile.AvgTicket * 5)
            {
                Add(25, "amount_5x_avg");
            }
            else if (profile.AvgTicket > 0 && p.Amount > profile.AvgTicket * 2)
            {
                Add(10, "amount_2x_avg");
            }

            if (profile.AccountAgeDays < 30)
            {
                Add(15, "new_account");
            }
        }

        if (velocity.CountLast10Min >= VelocityLimit)
        {
            Add(40, "high_velocity");
        }

        if (p.Amount >= 10_000m)
        {
            Add(10, "high_value");
        }

        return new RiskAssessment(Math.Min(score, 100), signals);
    }
}
