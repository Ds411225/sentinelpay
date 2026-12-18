using SentinelPay.Domain;

namespace SentinelPay.Tests;

public class RiskEngineTests
{
    private static readonly CustomerProfile Profile = new("c-001", "BR", 300m, 400, ["dev-a"], ["PT"]);

    private static PaymentRequested Payment(decimal amount = 150m, string country = "BR", string device = "dev-a", string customer = "c-001") =>
        new(Guid.NewGuid(), customer, "m-01", amount, "BRL", country, device, DateTimeOffset.UtcNow);

    [Fact]
    public void Normal_payment_is_low_risk()
    {
        var risk = RiskEngine.Assess(Payment(), Profile, new Velocity(0, 0));
        Assert.Equal(0, risk.Score);
        Assert.Equal(RiskBand.Low, risk.Band);
    }

    [Fact]
    public void Foreign_country_with_new_device_goes_to_agent()
    {
        var risk = RiskEngine.Assess(Payment(country: "US", device: "dev-x"), Profile, new Velocity(0, 0));
        Assert.Equal(45, risk.Score);
        Assert.Equal(RiskBand.Medium, risk.Band);
        Assert.Equal(new[] { "foreign_country", "new_device" }, risk.Signals);
    }

    [Fact]
    public void Card_testing_pattern_is_rejected_by_rules()
    {
        var risk = RiskEngine.Assess(Payment(amount: 12_000m, country: "NG", device: "dev-x"), Profile, new Velocity(0, 0));
        Assert.Equal(80, risk.Score);
        Assert.Equal(RiskBand.High, risk.Band);
    }

    [Fact]
    public void Unknown_customer_goes_to_agent()
    {
        var risk = RiskEngine.Assess(Payment(customer: "ghost"), null, new Velocity(0, 0));
        Assert.Equal(RiskBand.Medium, risk.Band);
        Assert.Contains("unknown_customer", risk.Signals);
    }

    [Fact]
    public void High_velocity_goes_to_agent()
    {
        var risk = RiskEngine.Assess(Payment(), Profile, new Velocity(5, 500m));
        Assert.Equal(RiskBand.Medium, risk.Band);
        Assert.Contains("high_velocity", risk.Signals);
    }
}

public class LedgerRulesTests
{
    [Theory]
    [InlineData("0.01")]
    [InlineData("10.00")]
    [InlineData("150.55")]
    [InlineData("999.99")]
    [InlineData("99999.99")]
    public void Every_journal_balances_to_zero(string value)
    {
        var amount = decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        var postings = LedgerRules.ForPayment("c-1", "m-1", amount);
        Assert.Equal(0m, postings.Sum(p => p.Amount));
        Assert.Equal(-amount, postings.Single(p => p.AccountId == "customer:c-1").Amount);
        Assert.All(postings, p => Assert.Equal(decimal.Round(p.Amount, 2), p.Amount));
    }

    [Fact]
    public void Fee_is_1_99_percent()
    {
        var postings = LedgerRules.ForPayment("c-1", "m-1", 100m);
        Assert.Equal(1.99m, postings.Single(p => p.AccountId == LedgerRules.FeeAccount).Amount);
        Assert.Equal(98.01m, postings.Single(p => p.AccountId == "merchant:m-1").Amount);
    }

    [Fact]
    public void Postings_are_ordered_to_avoid_deadlocks()
    {
        var accounts = LedgerRules.ForPayment("zz", "aa", 10m).Select(p => p.AccountId).ToArray();
        Assert.Equal(accounts.OrderBy(a => a, StringComparer.Ordinal), accounts);
    }

    [Fact]
    public void Rejects_non_positive_amount() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => LedgerRules.ForPayment("c", "m", 0m));
}
