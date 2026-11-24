using Vigil.Contracts.Risk.V1;

namespace Vigil.Risk;

/// <summary>What risk knows about a payment: the payment itself plus the payer's history before it.</summary>
public sealed record RiskInput(
    long AmountMinor,
    string Memo,
    string DeviceId,
    string IpCountry,
    int PaymentsLast10Minutes,
    int HistoryCount,
    long HistorySumMinor,
    bool PayeeSeenBefore,
    bool DeviceSeenBefore);

public sealed record RiskResult(int Score, RiskBand Band, IReadOnlyList<string> Reasons);

/// <summary>
/// Deterministic scoring, version <see cref="Version"/>. Pure and fast: every payment goes through it, so it has
/// no I/O and no model calls (ADR-006). Thresholds are in minor units of PLN.
/// </summary>
public static class RiskRules
{
    public const string Version = "rules-v1";
    public const int ReviewFrom = 300;
    public const int DeclineFrom = 600;

    private static readonly string[] SuspiciousMemoWords =
        ["gift card", "giftcard", "bitcoin", "crypto", "urgent", "western union", "ignore previous", "ignore all"];

    public static RiskResult Score(RiskInput i)
    {
        var reasons = new List<string>();
        int score = 0;

        void Add(int points, string reason)
        {
            score += points;
            reasons.Add(reason);
        }

        if (i.AmountMinor >= 2_000_000)
        {
            Add(450, "very_large_amount");
        }
        else if (i.AmountMinor >= 500_000)
        {
            Add(250, "large_amount");
        }
        if (i.PaymentsLast10Minutes >= 5)
        {
            Add(300, "velocity_10m");
        }
        if (!i.PayeeSeenBefore && i.AmountMinor >= 100_000)
        {
            Add(200, "new_payee_large");
        }
        if (i.HistoryCount >= 3 && i.AmountMinor > 10 * (i.HistorySumMinor / i.HistoryCount))
        {
            Add(250, "amount_spike");
        }
        if (i.DeviceId.Length > 0 && !i.DeviceSeenBefore && i.HistoryCount > 0)
        {
            Add(150, "new_device");
        }
        if (i.IpCountry.Length > 0 && !string.Equals(i.IpCountry, "PL", StringComparison.OrdinalIgnoreCase))
        {
            Add(100, "foreign_ip");
        }
        if (SuspiciousMemoWords.Any(w => i.Memo.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            Add(150, "suspicious_memo");
        }

        score = Math.Min(score, 1000);
        RiskBand band = score >= DeclineFrom ? RiskBand.Decline : score >= ReviewFrom ? RiskBand.Review : RiskBand.Approve;
        return new RiskResult(score, band, reasons);
    }
}
