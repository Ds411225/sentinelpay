using System.Text.Json;

namespace SentinelPay.Domain;

/// <summary>Nomes de exchange e routing keys usados por todos os serviços.</summary>
public static class Topics
{
    public const string Exchange = "sentinelpay";
    public const string PaymentRequested = "payment.requested";
    public const string PaymentApproved = "payment.approved";
    public const string PaymentRejected = "payment.rejected";
    public const string PaymentSettled = "payment.settled";
}

public sealed record PaymentRequested(
    Guid PaymentId,
    string CustomerId,
    string MerchantId,
    decimal Amount,
    string Currency,
    string Country,
    string DeviceId,
    DateTimeOffset CreatedAt);

public sealed record PaymentApproved(
    Guid PaymentId,
    string CustomerId,
    string MerchantId,
    decimal Amount,
    string Currency,
    int RiskScore,
    string DecidedBy,
    string Rationale);

public sealed record PaymentRejected(
    Guid PaymentId,
    int RiskScore,
    string DecidedBy,
    string Reason,
    string[] PolicyRefs);

public sealed record PaymentSettled(Guid PaymentId, Guid JournalId, DateTimeOffset SettledAt);

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
