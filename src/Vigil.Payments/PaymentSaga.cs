using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Vigil.Contracts;
using Vigil.Contracts.Common.V1;
using Vigil.Contracts.Ledger.V1;
using Vigil.Contracts.Payments.V1;

namespace Vigil.Payments;

public enum PaymentStatus { Initiated, InReview, Capturing, Releasing, Completed, Rejected }

public enum RiskDecision { Approve, Review, Decline }

public sealed record Payment(
    Guid Id,
    Guid PayerAccountId,
    Guid PayeeAccountId,
    long AmountMinor,
    string Currency,
    string Memo,
    PaymentStatus Status,
    bool FundsReserved,
    RiskDecision? RiskBand,
    int? RiskScore,
    IReadOnlyList<string> RiskReasons,
    DateTimeOffset? ReviewDeadline,
    string? RejectionReason,
    long Version,
    DateTimeOffset CreatedAt)
{
    public bool IsFinal => Status is PaymentStatus.Completed or PaymentStatus.Rejected;
}

/// <summary>A message the saga wants sent: written to the outbox in the same transaction as the new state.</summary>
public sealed record Outgoing(string Topic, IMessage Message);

/// <summary>
/// The result of one event. <see cref="Ignored"/> explains why nothing changed (a late or repeated event),
/// which is logged and counted rather than treated as an error.
/// </summary>
public sealed record SagaStep(Payment Payment, IReadOnlyList<Outgoing> Outgoing, string? Ignored = null)
{
    public bool Changed => Ignored is null;
}

/// <summary>
/// The payment state machine (docs/architecture.md §4, ADR-005). Pure: no I/O, no clock, so every transition is a
/// unit test. Funds are reserved and risk is assessed in parallel; the decision waits for both.
/// </summary>
public static class PaymentSaga
{
    public static SagaStep OnFundsReserved(Payment p, DateTimeOffset now, TimeSpan reviewWindow) =>
        p.Status != PaymentStatus.Initiated || p.FundsReserved
            ? Ignore(p, "funds already reserved or payment past initiation")
            : TryDecide(p with { FundsReserved = true }, now, reviewWindow);

    public static SagaStep OnReservationFailed(Payment p, string reason, DateTimeOffset now) =>
        p.Status != PaymentStatus.Initiated || p.FundsReserved
            ? Ignore(p, "reservation result after the payment moved on")
            : Reject(p, reason, now);

    public static SagaStep OnRiskAssessed(Payment p, RiskDecision band, int score, IReadOnlyList<string> reasons,
        DateTimeOffset now, TimeSpan reviewWindow)
    {
        if (p.RiskBand is not null)
        {
            return Ignore(p, "risk already assessed");
        }
        Payment scored = p with { RiskBand = band, RiskScore = score, RiskReasons = reasons };
        // A payment already rejected for lack of funds still records its score (useful for analysis).
        return p.Status == PaymentStatus.Initiated ? TryDecide(scored, now, reviewWindow) : new SagaStep(scored, []);
    }

    public static SagaStep OnCaseResolved(Payment p, bool approve) =>
        p.Status != PaymentStatus.InReview
            ? Ignore(p, "case resolved for a payment not in review")
            : approve ? Capture(p) : Release(p, "analyst_declined");

    public static SagaStep OnReviewDeadline(Payment p, DateTimeOffset now) =>
        p.Status != PaymentStatus.InReview || p.ReviewDeadline > now
            ? Ignore(p, "not in review or deadline not reached")
            : Release(p, "review_timeout");

    public static SagaStep OnFundsCaptured(Payment p, DateTimeOffset now) =>
        p.Status != PaymentStatus.Capturing
            ? Ignore(p, "capture confirmation for a payment that is not capturing")
            : new SagaStep(p with { Status = PaymentStatus.Completed }, [Event(new PaymentCompleted
            {
                PaymentId = p.Id.ToString(),
                PayerAccountId = p.PayerAccountId.ToString(),
                CompletedAt = Timestamp.FromDateTimeOffset(now),
            })]);

    public static SagaStep OnFundsReleased(Payment p, DateTimeOffset now) =>
        p.Status != PaymentStatus.Releasing
            ? Ignore(p, "release confirmation for a payment that is not releasing")
            : Reject(p, p.RejectionReason ?? "released", now);

    /// <summary>Decides once both the reservation and the risk band are in.</summary>
    private static SagaStep TryDecide(Payment p, DateTimeOffset now, TimeSpan reviewWindow)
    {
        if (!p.FundsReserved || p.RiskBand is null)
        {
            return new SagaStep(p, []); // waiting for the other half
        }
        return p.RiskBand switch
        {
            RiskDecision.Approve => Capture(p),
            RiskDecision.Decline => Release(p, "risk_declined"),
            _ => Review(p, now + reviewWindow),
        };
    }

    private static SagaStep Capture(Payment p) =>
        new(p with { Status = PaymentStatus.Capturing }, [Command(new CaptureFunds
        {
            PaymentId = p.Id.ToString(),
            PayerAccountId = p.PayerAccountId.ToString(),
            PayeeAccountId = p.PayeeAccountId.ToString(),
        })]);

    private static SagaStep Release(Payment p, string reason) =>
        new(p with { Status = PaymentStatus.Releasing, RejectionReason = reason }, [Command(new ReleaseFunds
        {
            PaymentId = p.Id.ToString(),
            PayerAccountId = p.PayerAccountId.ToString(),
        })]);

    private static SagaStep Review(Payment p, DateTimeOffset deadline)
    {
        var request = new PaymentReviewRequested
        {
            PaymentId = p.Id.ToString(),
            PayerAccountId = p.PayerAccountId.ToString(),
            PayeeAccountId = p.PayeeAccountId.ToString(),
            Amount = new Money { AmountMinor = p.AmountMinor, Currency = p.Currency },
            Memo = p.Memo,
            RiskScore = p.RiskScore ?? 0,
            ReviewDeadline = Timestamp.FromDateTimeOffset(deadline),
        };
        request.RiskReasons.AddRange(p.RiskReasons);
        return new SagaStep(p with { Status = PaymentStatus.InReview, ReviewDeadline = deadline }, [Event(request)]);
    }

    private static SagaStep Reject(Payment p, string reason, DateTimeOffset now) =>
        new(p with { Status = PaymentStatus.Rejected, RejectionReason = reason }, [Event(new PaymentRejected
        {
            PaymentId = p.Id.ToString(),
            PayerAccountId = p.PayerAccountId.ToString(),
            Reason = reason,
            RejectedAt = Timestamp.FromDateTimeOffset(now),
        })]);

    private static SagaStep Ignore(Payment p, string why) => new(p, [], why);

    private static Outgoing Event(IMessage message) => new(Topics.PaymentsEvents, message);

    private static Outgoing Command(IMessage message) => new(Topics.LedgerCommands, message);
}
