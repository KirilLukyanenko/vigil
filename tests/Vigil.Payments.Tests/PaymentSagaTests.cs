using Vigil.Contracts;
using Vigil.Contracts.Ledger.V1;
using Vigil.Contracts.Payments.V1;
using Vigil.Payments;
using Xunit;

namespace Vigil.Payments.Tests;

/// <summary>One test per transition of docs/architecture.md §4, plus the late and repeated events.</summary>
public sealed class PaymentSagaTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private static Payment NewPayment() => new(
        Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), 10_000, "PLN", "rent",
        PaymentStatus.Initiated, FundsReserved: false, RiskBand: null, RiskScore: null, RiskReasons: [],
        ReviewDeadline: null, RejectionReason: null, Version: 1, CreatedAt: Now.AddSeconds(-1));

    [Fact]
    public void Waits_for_risk_after_funds_are_reserved()
    {
        SagaStep step = PaymentSaga.OnFundsReserved(NewPayment(), Now, Window);

        Assert.True(step.Changed);
        Assert.Equal(PaymentStatus.Initiated, step.Payment.Status);
        Assert.True(step.Payment.FundsReserved);
        Assert.Empty(step.Outgoing);
    }

    [Fact]
    public void Waits_for_funds_after_risk_approves()
    {
        SagaStep step = PaymentSaga.OnRiskAssessed(NewPayment(), RiskDecision.Approve, 10, [], Now, Window);

        Assert.Equal(PaymentStatus.Initiated, step.Payment.Status);
        Assert.Equal(RiskDecision.Approve, step.Payment.RiskBand);
        Assert.Empty(step.Outgoing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Approved_and_reserved_captures_in_either_order(bool fundsFirst)
    {
        Payment p = NewPayment();
        SagaStep step = fundsFirst
            ? PaymentSaga.OnRiskAssessed(PaymentSaga.OnFundsReserved(p, Now, Window).Payment, RiskDecision.Approve, 10, [], Now, Window)
            : PaymentSaga.OnFundsReserved(PaymentSaga.OnRiskAssessed(p, RiskDecision.Approve, 10, [], Now, Window).Payment, Now, Window);

        Assert.Equal(PaymentStatus.Capturing, step.Payment.Status);
        Outgoing command = Assert.Single(step.Outgoing);
        Assert.Equal(Topics.LedgerCommands, command.Topic);
        var capture = Assert.IsType<CaptureFunds>(command.Message);
        Assert.Equal(p.PayeeAccountId.ToString(), capture.PayeeAccountId);
    }

    [Fact]
    public void Declined_releases_funds_with_reason()
    {
        Payment reserved = PaymentSaga.OnFundsReserved(NewPayment(), Now, Window).Payment;

        SagaStep step = PaymentSaga.OnRiskAssessed(reserved, RiskDecision.Decline, 900, ["velocity_10m"], Now, Window);

        Assert.Equal(PaymentStatus.Releasing, step.Payment.Status);
        Assert.Equal("risk_declined", step.Payment.RejectionReason);
        Assert.IsType<ReleaseFunds>(Assert.Single(step.Outgoing).Message);
    }

    [Fact]
    public void Review_band_requests_review_with_deadline()
    {
        Payment reserved = PaymentSaga.OnFundsReserved(NewPayment(), Now, Window).Payment;

        SagaStep step = PaymentSaga.OnRiskAssessed(reserved, RiskDecision.Review, 400, ["new_payee_large"], Now, Window);

        Assert.Equal(PaymentStatus.InReview, step.Payment.Status);
        Assert.Equal(Now + Window, step.Payment.ReviewDeadline);
        var request = Assert.IsType<PaymentReviewRequested>(Assert.Single(step.Outgoing).Message);
        Assert.Equal(400, request.RiskScore);
        Assert.Equal(["new_payee_large"], request.RiskReasons);
    }

    [Theory]
    [InlineData(true, PaymentStatus.Capturing, null)]
    [InlineData(false, PaymentStatus.Releasing, "analyst_declined")]
    public void Case_resolution_continues_the_flow(bool approve, PaymentStatus expected, string? reason)
    {
        SagaStep step = PaymentSaga.OnCaseResolved(InReview(), approve);

        Assert.Equal(expected, step.Payment.Status);
        Assert.Equal(reason, step.Payment.RejectionReason);
        Assert.Single(step.Outgoing);
    }

    [Fact]
    public void Review_deadline_releases_funds_only_after_it_passes()
    {
        Payment p = InReview();

        Assert.False(PaymentSaga.OnReviewDeadline(p, p.ReviewDeadline!.Value.AddSeconds(-1)).Changed);
        SagaStep step = PaymentSaga.OnReviewDeadline(p, p.ReviewDeadline!.Value.AddSeconds(1));

        Assert.Equal(PaymentStatus.Releasing, step.Payment.Status);
        Assert.Equal("review_timeout", step.Payment.RejectionReason);
    }

    [Fact]
    public void Capture_confirmation_completes()
    {
        Payment capturing = PaymentSaga.OnCaseResolved(InReview(), approve: true).Payment;

        SagaStep step = PaymentSaga.OnFundsCaptured(capturing, Now);

        Assert.Equal(PaymentStatus.Completed, step.Payment.Status);
        Assert.IsType<PaymentCompleted>(Assert.Single(step.Outgoing).Message);
    }

    [Fact]
    public void Release_confirmation_rejects_with_the_original_reason()
    {
        Payment releasing = PaymentSaga.OnReviewDeadline(InReview(), Now.AddHours(1)).Payment;

        SagaStep step = PaymentSaga.OnFundsReleased(releasing, Now);

        Assert.Equal(PaymentStatus.Rejected, step.Payment.Status);
        Assert.Equal("review_timeout", Assert.IsType<PaymentRejected>(Assert.Single(step.Outgoing).Message).Reason);
    }

    [Fact]
    public void Reservation_failure_rejects_without_touching_the_ledger()
    {
        SagaStep step = PaymentSaga.OnReservationFailed(NewPayment(), "insufficient_funds", Now);

        Assert.Equal(PaymentStatus.Rejected, step.Payment.Status);
        Assert.Equal(Topics.PaymentsEvents, Assert.Single(step.Outgoing).Topic);
    }

    [Fact]
    public void Risk_after_rejection_is_recorded_but_changes_nothing_else()
    {
        Payment rejected = PaymentSaga.OnReservationFailed(NewPayment(), "insufficient_funds", Now).Payment;

        SagaStep step = PaymentSaga.OnRiskAssessed(rejected, RiskDecision.Decline, 700, ["velocity_10m"], Now, Window);

        Assert.Equal(PaymentStatus.Rejected, step.Payment.Status);
        Assert.Equal(700, step.Payment.RiskScore);
        Assert.Empty(step.Outgoing);
    }

    [Fact]
    public void Repeated_and_late_events_are_ignored()
    {
        Payment capturing = PaymentSaga.OnCaseResolved(InReview(), approve: true).Payment;

        Assert.False(PaymentSaga.OnFundsReserved(capturing, Now, Window).Changed);
        Assert.False(PaymentSaga.OnRiskAssessed(capturing, RiskDecision.Decline, 900, [], Now, Window).Changed);
        Assert.False(PaymentSaga.OnCaseResolved(capturing, approve: false).Changed);
        Assert.False(PaymentSaga.OnFundsReleased(capturing, Now).Changed);
        Assert.False(PaymentSaga.OnReservationFailed(capturing, "insufficient_funds", Now).Changed);
    }

    private static Payment InReview()
    {
        Payment reserved = PaymentSaga.OnFundsReserved(NewPayment(), Now, Window).Payment;
        return PaymentSaga.OnRiskAssessed(reserved, RiskDecision.Review, 400, [], Now, Window).Payment;
    }
}
