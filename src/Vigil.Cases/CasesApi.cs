using Dapper;
using Google.Protobuf.WellKnownTypes;
using Npgsql;
using Vigil.Contracts;
using Vigil.Contracts.Cases.V1;
using Vigil.Messaging;

namespace Vigil.Cases;

public sealed record DecisionRequest(string Decision, string Analyst, string? Note);

public sealed class CaseView
{
    public Guid Id { get; set; }
    public Guid PaymentId { get; set; }
    public Guid PayerAccountId { get; set; }
    public Guid PayeeAccountId { get; set; }
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "";
    public string Memo { get; set; } = "";
    public int RiskScore { get; set; }
    public string[] RiskReasons { get; set; } = [];
    public DateTime ReviewDeadline { get; set; }
    public string Status { get; set; } = "";
    public string? Decision { get; set; }
    public string? DecidedBy { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>The analyst's queue. Deciding a case publishes <see cref="CaseResolved"/> through the outbox.</summary>
public static class CasesApi
{
    private const string Columns = """
        id AS Id, payment_id AS PaymentId, payer_account_id AS PayerAccountId, payee_account_id AS PayeeAccountId,
        amount_minor AS AmountMinor, currency AS Currency, memo AS Memo, risk_score AS RiskScore,
        risk_reasons AS RiskReasons, review_deadline AS ReviewDeadline, status AS Status, decision AS Decision,
        decided_by AS DecidedBy, note AS Note, created_at AS CreatedAt
        """;

    public static void MapCasesApi(this WebApplication app)
    {
        app.MapGet("/cases", async (string? status, Guid? payer, NpgsqlDataSource dataSource, CancellationToken ct) =>
        {
            await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
            var cases = payer is { } p
                ? await c.QueryAsync<CaseView>(new CommandDefinition(
                    $"SELECT {Columns} FROM cases WHERE payer_account_id = @p ORDER BY created_at DESC LIMIT 50",
                    new { p }, cancellationToken: ct))
                : await c.QueryAsync<CaseView>(new CommandDefinition(
                    $"SELECT {Columns} FROM cases WHERE status = @status ORDER BY review_deadline LIMIT 200",
                    new { status = status ?? "open" }, cancellationToken: ct));
            return Results.Ok(cases);
        }).WithSummary("Cases by status (open by default), most urgent first; or all cases of one payer (?payer=).");

        app.MapGet("/cases/{id:guid}", async (Guid id, NpgsqlDataSource dataSource, CancellationToken ct) =>
        {
            await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
            CaseView? found = await c.QuerySingleOrDefaultAsync<CaseView>(new CommandDefinition(
                $"SELECT {Columns} FROM cases WHERE id = @id", new { id }, cancellationToken: ct));
            if (found is null)
            {
                return Results.NotFound();
            }
            var recommendations = await c.QueryAsync(new CommandDefinition(
                """
                SELECT prompt_version AS "promptVersion", recommendation, confidence, reasons, evidence,
                       injection_suspected AS "injectionSuspected", model, cost_usd AS "costUsd",
                       latency_ms AS "latencyMs", tool_calls AS "toolCalls", created_at AS "createdAt"
                FROM recommendations WHERE case_id = @id ORDER BY created_at
                """, new { id }, cancellationToken: ct));
            return Results.Ok(new { @case = found, recommendations });
        });

        app.MapGet("/agent/spend", async (NpgsqlDataSource dataSource, CancellationToken ct) =>
        {
            await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
            double today = await c.ExecuteScalarAsync<double>(new CommandDefinition(
                "SELECT COALESCE(sum(cost_usd), 0) FROM recommendations WHERE created_at >= date_trunc('day', now())",
                cancellationToken: ct));
            return Results.Ok(new { todayUsd = today });
        }).WithSummary("What the AI investigator spent today (UTC), from recorded recommendations.");

        app.MapPost("/cases/{id:guid}/decision", DecideAsync)
            .WithSummary("Approve or decline an open case. 409 if it is already closed.");
    }

    private static async Task<IResult> DecideAsync(Guid id, DecisionRequest request, NpgsqlDataSource dataSource,
        TimeProvider time, CancellationToken ct)
    {
        string decision = request.Decision?.ToLowerInvariant() ?? "";
        if (decision is not ("approve" or "decline") || string.IsNullOrWhiteSpace(request.Analyst))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["decision"] = ["approve or decline, with the analyst's id."],
            });
        }

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        CaseView? open = await connection.QuerySingleOrDefaultAsync<CaseView>(new CommandDefinition(
            $"SELECT {Columns} FROM cases WHERE id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct));
        if (open is null)
        {
            return Results.NotFound();
        }
        if (open.Status != "open")
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"Case is {open.Status}");
        }

        string decidedBy = $"analyst:{request.Analyst.Trim()}";
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE cases SET status = 'resolved', decision = @decision, decided_by = @decidedBy, note = @Note, closed_at = now()
            WHERE id = @id
            """, new { id, decision, decidedBy, request.Note }, tx, cancellationToken: ct));
        await Outbox.EnqueueAsync(tx, Topics.CasesEvents, open.PayerAccountId.ToString(), new CaseResolved
        {
            CaseId = id.ToString(),
            PaymentId = open.PaymentId.ToString(),
            PayerAccountId = open.PayerAccountId.ToString(),
            Decision = decision == "approve" ? CaseDecision.Approve : CaseDecision.Decline,
            DecidedBy = decidedBy,
            Note = request.Note ?? "",
            DecidedAt = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
        }, open.PaymentId.ToString(), ct: ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { id, status = "resolved", decision, decidedBy });
    }
}
