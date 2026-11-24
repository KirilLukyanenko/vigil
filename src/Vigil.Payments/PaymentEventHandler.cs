using System.Diagnostics;
using System.Diagnostics.Metrics;
using Npgsql;
using Vigil.Contracts.Cases.V1;
using Vigil.Contracts.Ledger.V1;
using Vigil.Contracts.Risk.V1;
using Vigil.Messaging;

namespace Vigil.Payments;

public sealed class PaymentsOptions
{
    /// <summary>How long a payment may wait for an analyst before its funds are released.</summary>
    public TimeSpan ReviewWindow { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>Saga metrics: transitions, ignored events and time from acceptance to a final state.</summary>
public sealed class PaymentsTelemetry
{
    public PaymentsTelemetry(IMeterFactory meters)
    {
        Meter meter = meters.Create("Vigil.Payments");
        Transitions = meter.CreateCounter<long>("vigil.payments.transitions");
        Ignored = meter.CreateCounter<long>("vigil.payments.ignored_events");
        TimeToFinal = meter.CreateHistogram<double>("vigil.payments.time_to_final", unit: "s");
    }

    public Counter<long> Transitions { get; }
    public Counter<long> Ignored { get; }
    public Histogram<double> TimeToFinal { get; }
}

/// <summary>
/// Advances the payment saga on events from the ledger, risk and cases. Inbox row, new state and outgoing
/// messages commit in one transaction (ADR-003, ADR-005).
/// </summary>
public sealed class PaymentEventHandler(
    NpgsqlDataSource dataSource,
    PaymentsOptions options,
    PaymentsTelemetry telemetry,
    TimeProvider time,
    ILogger<PaymentEventHandler> logger) : IMessageHandler
{
    public const string ConsumerGroup = "payments";

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        string? paymentId = message.Payload switch
        {
            FundsReserved e => e.PaymentId,
            FundsReservationFailed e => e.PaymentId,
            FundsCaptured e => e.PaymentId,
            FundsReleased e => e.PaymentId,
            RiskAssessed e => e.PaymentId,
            CaseResolved e => e.PaymentId,
            _ => null,
        };
        if (paymentId is null)
        {
            return; // another type on a topic we read; not ours
        }

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        if (!await Inbox.TryMarkHandledAsync(tx, ConsumerGroup, message.Envelope.MessageId, ct))
        {
            return;
        }
        Payment payment = await PaymentStore.GetForUpdateAsync(tx, Guid.Parse(paymentId), ct)
            ?? throw new InvalidOperationException($"event {message.Envelope.Type} for unknown payment {paymentId}");

        DateTimeOffset now = time.GetUtcNow();
        SagaStep step = message.Payload switch
        {
            FundsReserved => PaymentSaga.OnFundsReserved(payment, now, options.ReviewWindow),
            FundsReservationFailed e => PaymentSaga.OnReservationFailed(payment, e.Reason, now),
            FundsCaptured => PaymentSaga.OnFundsCaptured(payment, now),
            FundsReleased => PaymentSaga.OnFundsReleased(payment, now),
            RiskAssessed e => PaymentSaga.OnRiskAssessed(payment, Map(e.Band), e.Score, [.. e.Reasons], now, options.ReviewWindow),
            CaseResolved e => PaymentSaga.OnCaseResolved(payment, e.Decision == CaseDecision.Approve),
            _ => throw new UnreachableException(),
        };

        await ApplyAsync(tx, payment, step, message.Envelope.CorrelationId, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Saves a saga step and queues its messages. Shared with the review deadline sweeper.</summary>
    internal async Task ApplyAsync(NpgsqlTransaction tx, Payment before, SagaStep step, string correlationId, CancellationToken ct)
    {
        if (!step.Changed)
        {
            logger.LogInformation("Payment {PaymentId} in {Status}: ignored event ({Why})", before.Id, before.Status, step.Ignored);
            telemetry.Ignored.Add(1, new TagList { { "status", before.Status.ToString() } });
            return;
        }
        await PaymentStore.SaveAsync(tx, step.Payment, before.Version, ct);
        foreach (Outgoing outgoing in step.Outgoing)
        {
            await Outbox.EnqueueAsync(tx, outgoing.Topic, before.PayerAccountId.ToString(), outgoing.Message, correlationId, ct: ct);
        }
        if (step.Payment.Status != before.Status)
        {
            telemetry.Transitions.Add(1, new TagList { { "from", before.Status.ToString() }, { "to", step.Payment.Status.ToString() } });
            if (step.Payment.IsFinal)
            {
                telemetry.TimeToFinal.Record((time.GetUtcNow() - before.CreatedAt).TotalSeconds,
                    new TagList { { "status", step.Payment.Status.ToString() }, { "reason", step.Payment.RejectionReason ?? "" } });
            }
        }
    }

    private static RiskDecision Map(RiskBand band) => band switch
    {
        RiskBand.Approve => RiskDecision.Approve,
        RiskBand.Decline => RiskDecision.Decline,
        _ => RiskDecision.Review, // unknown or unspecified: a human looks at it
    };
}

/// <summary>Releases the funds of reviews nobody finished in time (ADR-005). Safe to run on every replica.</summary>
public sealed class ReviewDeadlineSweeper(
    NpgsqlDataSource dataSource,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<ReviewDeadlineSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Review deadline sweep failed");
            }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        PaymentEventHandler handler = scope.ServiceProvider.GetRequiredService<PaymentEventHandler>();
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        // SKIP LOCKED: replicas share the work, and rows a consumer is updating right now are left for next time.
        var ids = await Dapper.SqlMapper.QueryAsync<Guid>(connection, new Dapper.CommandDefinition(
            """
            SELECT id FROM payments WHERE status = 'InReview' AND review_deadline < now()
            ORDER BY review_deadline LIMIT 100 FOR UPDATE SKIP LOCKED
            """, transaction: tx, cancellationToken: ct));
        DateTimeOffset now = time.GetUtcNow();
        foreach (Guid id in ids)
        {
            Payment payment = (await PaymentStore.GetForUpdateAsync(tx, id, ct))!;
            await handler.ApplyAsync(tx, payment, PaymentSaga.OnReviewDeadline(payment, now), id.ToString(), ct);
        }
        await tx.CommitAsync(ct);
    }
}
