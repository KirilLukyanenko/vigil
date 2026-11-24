using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Google.Protobuf.WellKnownTypes;
using Npgsql;
using Vigil.Contracts;
using Vigil.Contracts.Common.V1;
using Vigil.Contracts.Ledger.V1;
using Vigil.Contracts.Payments.V1;
using Vigil.Messaging;

namespace Vigil.Payments;

public sealed record CreatePaymentRequest(
    Guid PayerAccountId,
    Guid PayeeAccountId,
    long AmountMinor,
    string Currency,
    string? Memo,
    string? DeviceId,
    string? IpCountry);

public sealed record PaymentAccepted(Guid PaymentId, string Status);

public sealed record PaymentView(
    Guid PaymentId, Guid PayerAccountId, Guid PayeeAccountId, long AmountMinor, string Currency, string Status,
    bool FundsReserved, string? RiskBand, int? RiskScore, IReadOnlyList<string> RiskReasons,
    DateTimeOffset? ReviewDeadline, string? RejectionReason, DateTimeOffset CreatedAt);

public static class PaymentsApi
{
    public const string IdempotencyHeader = "Idempotency-Key";
    private const int MaxMemoLength = 140;

    public static void MapPaymentsApi(this WebApplication app)
    {
        app.MapPost("/payments", CreateAsync)
            .WithSummary("Accept a payment. Requires an Idempotency-Key header; repeating it with the same body returns the same response.");
        app.MapGet("/payments/{id:guid}", async (Guid id, NpgsqlDataSource dataSource, CancellationToken ct) =>
            await PaymentStore.GetAsync(dataSource, id, ct) is { } p ? Results.Ok(ToView(p)) : Results.NotFound());
        app.MapGet("/accounts/{id:guid}/payments", async (Guid id, string? role, int? limit, NpgsqlDataSource dataSource, CancellationToken ct) =>
        {
            // Read-only history for the investigator and analysts: sent (role=payer, default) or received (role=payee).
            string column = role == "payee" ? "payee_account_id" : "payer_account_id";
            await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
            var rows = await c.QueryAsync(new CommandDefinition(
                $"""
                SELECT id AS "paymentId", payer_account_id AS "payerAccountId", payee_account_id AS "payeeAccountId",
                       amount_minor AS "amountMinor", currency, status, rejection_reason AS "rejectionReason",
                       risk_score AS "riskScore", created_at AS "createdAt"
                FROM payments WHERE {column} = @id ORDER BY created_at DESC LIMIT @limit
                """, new { id, limit = Math.Clamp(limit ?? 20, 1, 100) }, cancellationToken: ct));
            return Results.Ok(rows);
        }).WithSummary("Recent payments of an account, newest first. Read-only.");
        app.MapGet("/accounts/demo", () => Results.Ok(new
        {
            currency = DemoAccounts.Currency,
            customers = DemoAccounts.Customers,
            merchants = DemoAccounts.Merchants,
        })).WithSummary("Synthetic demo accounts (seeded by the ledger in local and lab runs).");
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http, CreatePaymentRequest request, NpgsqlDataSource dataSource, TimeProvider time, CancellationToken ct)
    {
        string? key = http.Request.Headers[IdempotencyHeader];
        Dictionary<string, string[]> errors = Validate(request, key);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        byte[] hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request with { Currency = request.Currency.ToUpperInvariant() }));
        var paymentId = Guid.CreateVersion7(time.GetUtcNow());
        string currency = request.Currency.ToUpperInvariant();

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        // A concurrent request with the same key blocks on the unique index until the first commits, then sees it.
        Guid? inserted = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            """
            INSERT INTO payments (id, idempotency_key, request_hash, payer_account_id, payee_account_id, amount_minor,
                                  currency, memo, device_id, ip_country, status)
            VALUES (@paymentId, @key, @hash, @PayerAccountId, @PayeeAccountId, @AmountMinor, @currency, @memo,
                    @DeviceId, @IpCountry, 'Initiated')
            ON CONFLICT (idempotency_key) DO NOTHING RETURNING id
            """, new
            {
                paymentId, key, hash, request.PayerAccountId, request.PayeeAccountId, request.AmountMinor, currency,
                memo = request.Memo ?? "", request.DeviceId, request.IpCountry,
            }, tx, cancellationToken: ct));

        if (inserted is null)
        {
            var existing = await connection.QuerySingleAsync<(Guid Id, byte[] Hash)>(new CommandDefinition(
                "SELECT id, request_hash FROM payments WHERE idempotency_key = @key", new { key }, tx, cancellationToken: ct));
            if (!CryptographicOperations.FixedTimeEquals(existing.Hash, hash))
            {
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Idempotency key reused with a different request");
            }
            http.Response.Headers["Idempotent-Replayed"] = "true";
            return Accepted(existing.Id);
        }

        string payer = request.PayerAccountId.ToString();
        var amount = new Money { AmountMinor = request.AmountMinor, Currency = currency };
        await Outbox.EnqueueAsync(tx, Topics.PaymentsEvents, payer, new PaymentInitiated
        {
            PaymentId = paymentId.ToString(),
            PayerAccountId = payer,
            PayeeAccountId = request.PayeeAccountId.ToString(),
            Amount = amount,
            Memo = request.Memo ?? "",
            DeviceId = request.DeviceId ?? "",
            IpCountry = request.IpCountry ?? "",
            InitiatedAt = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
        }, paymentId.ToString(), ct: ct);
        // Reserve right away, in parallel with scoring (docs/architecture.md §4).
        await Outbox.EnqueueAsync(tx, Topics.LedgerCommands, payer, new ReserveFunds
        {
            PaymentId = paymentId.ToString(),
            PayerAccountId = payer,
            PayeeAccountId = request.PayeeAccountId.ToString(),
            Amount = amount,
        }, paymentId.ToString(), ct: ct);
        await tx.CommitAsync(ct);
        return Accepted(paymentId);
    }

    // The same body for a first call and a replay, so clients can retry blindly.
    private static IResult Accepted(Guid id) =>
        Results.Accepted($"/payments/{id}", new PaymentAccepted(id, "Accepted"));

    internal static Dictionary<string, string[]> Validate(CreatePaymentRequest r, string? idempotencyKey)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
        {
            errors[IdempotencyHeader] = ["Required, at most 100 characters."];
        }
        if (r.AmountMinor <= 0)
        {
            errors[nameof(r.AmountMinor)] = ["Must be positive (minor units)."];
        }
        if (r.Currency is not { Length: 3 } || !r.Currency.All(char.IsAsciiLetter))
        {
            errors[nameof(r.Currency)] = ["ISO 4217 code, three letters."];
        }
        if (r.PayerAccountId == Guid.Empty || r.PayeeAccountId == Guid.Empty || r.PayerAccountId == r.PayeeAccountId)
        {
            errors[nameof(r.PayeeAccountId)] = ["Payer and payee are required and must differ."];
        }
        if (r.Memo is { Length: > MaxMemoLength })
        {
            errors[nameof(r.Memo)] = [$"At most {MaxMemoLength} characters."];
        }
        return errors;
    }

    private static PaymentView ToView(Payment p) => new(
        p.Id, p.PayerAccountId, p.PayeeAccountId, p.AmountMinor, p.Currency, p.Status.ToString(), p.FundsReserved,
        p.RiskBand?.ToString(), p.RiskScore, p.RiskReasons, p.ReviewDeadline, p.RejectionReason, p.CreatedAt);
}
