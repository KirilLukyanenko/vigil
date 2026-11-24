using System.Diagnostics;
using System.Diagnostics.Metrics;
using Google.Protobuf;
using StackExchange.Redis;
using Vigil.Contracts;
using Vigil.Contracts.Payments.V1;
using Vigil.Contracts.Risk.V1;
using Vigil.Messaging;

namespace Vigil.Risk;

/// <summary>
/// Scores each new payment and publishes <see cref="RiskAssessed"/>.
/// Risk has no database, so it cannot use an outbox. Instead it is idempotent by construction:
/// features use the payment's own timestamp (event time), the result is stored per payment before publishing, and
/// the message id is derived from the payment id. A replay after a crash republishes the same message with the
/// same id, which the payments inbox drops.
/// </summary>
public sealed class RiskHandler(
    IConnectionMultiplexer redis,
    MessagePublisher publisher,
    RiskTelemetry telemetry,
    ILogger<RiskHandler> logger) : IMessageHandler
{
    public const string ConsumerGroup = "risk";
    private static readonly TimeSpan FeatureTtl = TimeSpan.FromDays(30);

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.Payload is not PaymentInitiated payment)
        {
            return;
        }
        long started = Stopwatch.GetTimestamp();
        IDatabase db = redis.GetDatabase();
        string resultKey = $"risk:result:{payment.PaymentId}";

        RedisValue stored = await db.StringGetAsync(resultKey);
        RiskAssessed assessed;
        if (stored.HasValue)
        {
            assessed = RiskAssessed.Parser.ParseFrom((byte[])stored!);
            logger.LogInformation("Payment {PaymentId} already scored; republishing the stored result", payment.PaymentId);
        }
        else
        {
            assessed = await ScoreAndRecordAsync(db, payment, resultKey);
            telemetry.Scored.Add(1, new TagList { { "band", assessed.Band.ToString() } });
        }

        await publisher.PublishAsync(Topics.RiskEvents, message.Envelope.Key, assessed,
            DemoAccounts.DeterministicGuid($"risk-assessed:{payment.PaymentId}"), message.Envelope.CorrelationId, ct);
        telemetry.Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
    }

    private static async Task<RiskAssessed> ScoreAndRecordAsync(IDatabase db, PaymentInitiated p, string resultKey)
    {
        // Keys share a hash tag so one payer's data lives on one Redis cluster slot.
        string prefix = $"risk:{{{p.PayerAccountId}}}";
        long at = (p.InitiatedAt?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();

        Task<long> recent = db.SortedSetLengthAsync($"{prefix}:tx", at - (long)TimeSpan.FromMinutes(10).TotalMilliseconds, at, Exclude.Stop);
        Task<HashEntry[]> stats = db.HashGetAllAsync($"{prefix}:stats");
        Task<bool> payeeSeen = db.HashExistsAsync($"{prefix}:payees", p.PayeeAccountId);
        Task<bool> deviceSeen = p.DeviceId.Length > 0 ? db.SetContainsAsync($"{prefix}:devices", p.DeviceId) : Task.FromResult(false);
        await Task.WhenAll(recent, stats, payeeSeen, deviceSeen);

        Dictionary<string, long> s = (await stats).ToDictionary(e => e.Name.ToString(), e => (long)e.Value);
        RiskResult result = RiskRules.Score(new RiskInput(
            p.Amount.AmountMinor, p.Memo, p.DeviceId, p.IpCountry,
            (int)await recent, (int)s.GetValueOrDefault("count"), s.GetValueOrDefault("sum"),
            await payeeSeen, await deviceSeen));

        var assessed = new RiskAssessed
        {
            PaymentId = p.PaymentId,
            PayerAccountId = p.PayerAccountId,
            Score = result.Score,
            Band = result.Band,
            ModelVersion = RiskRules.Version,
        };
        assessed.Reasons.AddRange(result.Reasons);

        // Record the result and update the features atomically, so a replay either sees both or neither.
        ITransaction tx = db.CreateTransaction();
        _ = tx.StringSetAsync(resultKey, assessed.ToByteArray(), TimeSpan.FromDays(7));
        _ = tx.SortedSetAddAsync($"{prefix}:tx", p.PaymentId, at);
        _ = tx.SortedSetRemoveRangeByScoreAsync($"{prefix}:tx", 0, at - (long)TimeSpan.FromDays(1).TotalMilliseconds);
        _ = tx.HashIncrementAsync($"{prefix}:stats", "count");
        _ = tx.HashIncrementAsync($"{prefix}:stats", "sum", p.Amount.AmountMinor);
        _ = tx.HashSetAsync($"{prefix}:payees", p.PayeeAccountId, at);
        if (p.DeviceId.Length > 0)
        {
            _ = tx.SetAddAsync($"{prefix}:devices", p.DeviceId);
        }
        foreach (string suffix in new[] { "tx", "stats", "payees", "devices" })
        {
            _ = tx.KeyExpireAsync($"{prefix}:{suffix}", FeatureTtl);
        }
        if (!await tx.ExecuteAsync())
        {
            throw new InvalidOperationException("Redis transaction was not committed");
        }
        return assessed;
    }
}

public sealed class RiskTelemetry
{
    public RiskTelemetry(IMeterFactory meters)
    {
        Meter meter = meters.Create("Vigil.Risk");
        Scored = meter.CreateCounter<long>("vigil.risk.scored", description: "Payments scored, by band");
        Duration = meter.CreateHistogram<double>("vigil.risk.duration", unit: "s");
    }

    public Counter<long> Scored { get; }
    public Histogram<double> Duration { get; }
}
