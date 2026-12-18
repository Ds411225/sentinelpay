using Npgsql;
using NpgsqlTypes;
using SentinelPay.Domain;

namespace SentinelPay.Infrastructure;

/// <summary>Leituras do contexto de fraude (perfil e velocidade), usadas pelas regras e pelas ferramentas MCP.</summary>
public static class FraudData
{
    public static async Task<CustomerProfile?> LoadProfileAsync(NpgsqlDataSource db, string customerId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            select customer_id, home_country, avg_ticket, account_age_days, known_devices, travel_countries
            from fraud.customer_profile where customer_id = @id
            """);
        cmd.Parameters.Add(Db.P("id", NpgsqlDbType.Text, customerId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            return null;
        }

        return new CustomerProfile(
            r.GetString(0), r.GetString(1), r.GetDecimal(2), r.GetInt32(3),
            r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5));
    }

    public static async Task<Velocity> LoadVelocityAsync(NpgsqlDataSource db, string customerId, int minutes, Guid? excludePaymentId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            select count(*)::int, coalesce(sum(amount), 0) from fraud.history
            where customer_id = @id and created_at > now() - make_interval(mins => @m)
              and (@exclude::uuid is null or payment_id <> @exclude)
            """);
        cmd.Parameters.Add(Db.P("id", NpgsqlDbType.Text, customerId));
        cmd.Parameters.Add(Db.P("m", NpgsqlDbType.Integer, minutes));
        cmd.Parameters.Add(Db.P("exclude", NpgsqlDbType.Uuid, excludePaymentId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new Velocity(r.GetInt32(0), r.GetDecimal(1));
    }
}
