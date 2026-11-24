using Dapper;
using Npgsql;

namespace Vigil.Payments;

/// <summary>Reads and writes payment rows. Every write is guarded by the version the caller read.</summary>
public static class PaymentStore
{
    private const string Columns = """
        id AS Id, payer_account_id AS PayerAccountId, payee_account_id AS PayeeAccountId, amount_minor AS AmountMinor,
        currency AS Currency, memo AS Memo, status AS Status, funds_reserved AS FundsReserved, risk_band AS RiskBand,
        risk_score AS RiskScore, risk_reasons AS RiskReasons, review_deadline AS ReviewDeadline,
        rejection_reason AS RejectionReason, version AS Version, created_at AS CreatedAt
        """;

    public static async Task<Payment?> GetForUpdateAsync(NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        Row? row = await tx.Connection!.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM payments WHERE id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct));
        return row?.ToPayment();
    }

    public static async Task<Payment?> GetAsync(NpgsqlDataSource dataSource, Guid id, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        Row? row = await connection.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM payments WHERE id = @id", new { id }, cancellationToken: ct));
        return row?.ToPayment();
    }

    /// <summary>Saves the new state if nobody changed the row since <paramref name="readVersion"/>.</summary>
    public static async Task SaveAsync(NpgsqlTransaction tx, Payment p, long readVersion, CancellationToken ct)
    {
        int rows = await tx.Connection!.ExecuteAsync(new CommandDefinition(
            """
            UPDATE payments SET status = @Status, funds_reserved = @FundsReserved, risk_band = @RiskBand,
                risk_score = @RiskScore, risk_reasons = @RiskReasons, review_deadline = @ReviewDeadline,
                rejection_reason = @RejectionReason, version = version + 1, updated_at = now(),
                completed_at = CASE WHEN @IsFinal THEN now() ELSE completed_at END
            WHERE id = @Id AND version = @readVersion
            """, new
            {
                p.Id,
                Status = p.Status.ToString(),
                p.FundsReserved,
                RiskBand = p.RiskBand?.ToString(),
                p.RiskScore,
                RiskReasons = p.RiskReasons.ToArray(),
                p.ReviewDeadline,
                p.RejectionReason,
                p.IsFinal,
                readVersion,
            }, tx, cancellationToken: ct));
        if (rows != 1)
        {
            throw new DBConcurrencyException($"payment {p.Id} changed concurrently");
        }
    }

    // Settable properties rather than a positional record: Dapper's constructor matching needs exact column types
    // (text[] arrives as Array, timestamptz as DateTime).
    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid PayerAccountId { get; set; }
        public Guid PayeeAccountId { get; set; }
        public long AmountMinor { get; set; }
        public string Currency { get; set; } = "";
        public string Memo { get; set; } = "";
        public string Status { get; set; } = "";
        public bool FundsReserved { get; set; }
        public string? RiskBand { get; set; }
        public int? RiskScore { get; set; }
        public string[] RiskReasons { get; set; } = [];
        public DateTime? ReviewDeadline { get; set; }
        public string? RejectionReason { get; set; }
        public long Version { get; set; }
        public DateTime CreatedAt { get; set; }

        public Payment ToPayment() => new(
            Id, PayerAccountId, PayeeAccountId, AmountMinor, Currency, Memo, Enum.Parse<PaymentStatus>(Status), FundsReserved,
            RiskBand is null ? null : Enum.Parse<RiskDecision>(RiskBand), RiskScore, RiskReasons,
            ReviewDeadline is null ? null : Utc(ReviewDeadline.Value), RejectionReason, Version, Utc(CreatedAt));

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}

public sealed class DBConcurrencyException(string message) : Exception(message);
