using Dapper;
using Npgsql;
using Vigil.Contracts;
using Vigil.Contracts.Cases.V1;
using Vigil.Contracts.Payments.V1;
using Vigil.Messaging;

namespace Vigil.Cases;

/// <summary>
/// Opens a case when a payment enters review, and closes it as expired when the payments saga released the funds
/// because nobody decided in time.
/// </summary>
public sealed class CaseHandler(NpgsqlDataSource dataSource, ILogger<CaseHandler> logger) : IMessageHandler
{
    public const string ConsumerGroup = "cases";

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.Payload is not (PaymentReviewRequested or PaymentRejected))
        {
            return;
        }
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        if (!await Inbox.TryMarkHandledAsync(tx, ConsumerGroup, message.Envelope.MessageId, ct))
        {
            return;
        }

        switch (message.Payload)
        {
            case PaymentReviewRequested r:
                await OpenAsync(tx, r, message, ct);
                break;
            case PaymentRejected { Reason: "review_timeout" } r:
                int expired = await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE cases SET status = 'expired', closed_at = now() WHERE payment_id = @id AND status = 'open'",
                    new { id = Guid.Parse(r.PaymentId) }, tx, cancellationToken: ct));
                if (expired > 0)
                {
                    logger.LogWarning("Case for payment {PaymentId} expired without a decision", r.PaymentId);
                }
                break;
        }
        await tx.CommitAsync(ct);
    }

    private static async Task OpenAsync(NpgsqlTransaction tx, PaymentReviewRequested r, IncomingMessage message, CancellationToken ct)
    {
        var caseId = Guid.CreateVersion7();
        Guid? inserted = await tx.Connection!.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            """
            INSERT INTO cases (id, payment_id, payer_account_id, payee_account_id, amount_minor, currency, memo,
                               risk_score, risk_reasons, review_deadline, status)
            VALUES (@caseId, @PaymentId, @Payer, @Payee, @Amount, @Currency, @Memo, @Score, @Reasons, @Deadline, 'open')
            ON CONFLICT (payment_id) DO NOTHING RETURNING id
            """, new
            {
                caseId,
                PaymentId = Guid.Parse(r.PaymentId),
                Payer = Guid.Parse(r.PayerAccountId),
                Payee = Guid.Parse(r.PayeeAccountId),
                Amount = r.Amount.AmountMinor,
                r.Amount.Currency,
                r.Memo,
                Score = r.RiskScore,
                Reasons = r.RiskReasons.ToArray(),
                Deadline = r.ReviewDeadline.ToDateTimeOffset(),
            }, tx, cancellationToken: ct));
        if (inserted is null)
        {
            return; // a case for this payment already exists
        }

        var opened = new CaseOpened
        {
            CaseId = caseId.ToString(),
            PaymentId = r.PaymentId,
            PayerAccountId = r.PayerAccountId,
            RiskScore = r.RiskScore,
            ReviewDeadline = r.ReviewDeadline,
        };
        opened.RiskReasons.AddRange(r.RiskReasons);
        await Outbox.EnqueueAsync(tx, Topics.CasesEvents, message.Envelope.Key, opened, message.Envelope.CorrelationId, ct: ct);
    }
}
