using System.Diagnostics.Metrics;
using Dapper;
using Npgsql;

namespace Vigil.Ledger;

/// <summary>
/// The ledger's invariants, recomputed from the journal. Every count except <see cref="OpenHolds"/> must be zero;
/// load and chaos tests use this as their oracle (ADR-011).
/// <see cref="RunAsync"/> reads the whole journal, so its cost grows with history; the periodic check is
/// <see cref="Reconciler"/> (ADR-012).
/// </summary>
public sealed record ReconciliationReport(
    long UnbalancedEntries,
    long CachedBalanceMismatches,
    long NegativeCachedBalances,
    long SettlementsWithoutReservation,
    long NegativeHolds,
    long OpenHolds,
    DateTimeOffset CheckedAt)
{
    public bool Healthy => UnbalancedEntries == 0 && CachedBalanceMismatches == 0 && NegativeCachedBalances == 0
                           && SettlementsWithoutReservation == 0 && NegativeHolds == 0;

    /// <summary>Enough for a few million postings on a node short of CPU, where 30 seconds were not (ADR-012).</summary>
    public static readonly TimeSpan FullTimeout = TimeSpan.FromMinutes(2);

    public static async Task<ReconciliationReport> RunAsync(NpgsqlDataSource dataSource, TimeProvider time, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        // REPEATABLE READ: all checks see one snapshot, so in-flight payments cannot produce false alarms.
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        return await ComputeAsync(tx, time.GetUtcNow(), FullTimeout, ct);
    }

    /// <summary>All checks from the whole journal, in the caller's REPEATABLE READ transaction.</summary>
    internal static async Task<ReconciliationReport> ComputeAsync(NpgsqlTransaction tx, DateTimeOffset checkedAt, TimeSpan timeout, CancellationToken ct)
    {
        var counts = await tx.Connection!.QuerySingleAsync<Counts>(new CommandDefinition(
            """
            SELECT
              (SELECT count(*) FROM (SELECT 1 FROM postings GROUP BY entry_id, currency HAVING sum(amount_minor) <> 0) u) AS Unbalanced,
              (SELECT count(*) FROM accounts a WHERE a.cached AND a.balance_minor <>
                  COALESCE((SELECT sum(p.amount_minor) FROM postings p WHERE p.account_id = a.id), 0)) AS Mismatches,
              (SELECT count(*) FROM accounts WHERE cached AND balance_minor < 0) AS Negative,
              (SELECT count(*) FROM journal_entries s WHERE s.operation IN ('capture', 'release') AND NOT EXISTS
                  (SELECT 1 FROM journal_entries r WHERE r.payment_id = s.payment_id AND r.operation = 'reserve')) AS Orphans,
              (SELECT count(*) FROM (SELECT p.account_id FROM postings p JOIN accounts a ON a.id = p.account_id
                  WHERE a.kind = 'holds' GROUP BY p.account_id HAVING sum(p.amount_minor) < 0) h) AS NegativeHolds,
              (SELECT count(*) FROM journal_entries r WHERE r.operation = 'reserve' AND NOT EXISTS
                  (SELECT 1 FROM journal_entries s WHERE s.payment_id = r.payment_id AND s.operation IN ('capture', 'release'))) AS OpenHolds
            """, transaction: tx, commandTimeout: (int)timeout.TotalSeconds, cancellationToken: ct));
        return new ReconciliationReport(counts.Unbalanced, counts.Mismatches, counts.Negative, counts.Orphans,
            counts.NegativeHolds, counts.OpenHolds, checkedAt);
    }

    private sealed record Counts(long Unbalanced, long Mismatches, long Negative, long Orphans, long NegativeHolds, long OpenHolds);
}

/// <summary>
/// Lets one replica check the ledger every 30 seconds and exports the shared result from every replica as gauges
/// (alert when any is above zero). All replicas report the same row, so an alert clears for all of them, whichever
/// replica ran the check that found or cleared the problem.
/// </summary>
public sealed class ReconciliationService(Reconciler reconciler, ReconciliationOptions options, TimeProvider time,
    IMeterFactory meters, ILogger<ReconciliationService> logger) : BackgroundService
{
    private readonly DateTimeOffset _startedAt = time.GetUtcNow();
    private ReconciliationReport? _last;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Meter meter = meters.Create("Vigil.Ledger");
        meter.CreateObservableGauge("vigil.ledger.unbalanced_entries", () => _last?.UnbalancedEntries ?? 0);
        meter.CreateObservableGauge("vigil.ledger.cached_balance_mismatches", () => _last?.CachedBalanceMismatches ?? 0);
        meter.CreateObservableGauge("vigil.ledger.settlements_without_reservation", () => _last?.SettlementsWithoutReservation ?? 0);
        meter.CreateObservableGauge("vigil.ledger.open_holds", () => _last?.OpenHolds ?? 0);
        // One replica checks for all, so "nobody checks" must be visible: the other gauges would just keep their values.
        meter.CreateObservableGauge("vigil.ledger.reconciliation_age",
            () => (time.GetUtcNow() - (_last?.CheckedAt ?? _startedAt)).TotalSeconds, "s");

        using var timer = new PeriodicTimer(options.Tick, time);
        do
        {
            try
            {
                ReconciliationRun? run = await reconciler.RunIfDueAsync(stoppingToken);
                if (run is { Report.Healthy: false })
                {
                    logger.LogCritical("Ledger reconciliation failed: {@Report}", run.Report);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Reconciliation run failed");
            }

            try
            {
                _last = await reconciler.ReadLastAsync(stoppingToken) ?? _last;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Reading the reconciliation result failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
