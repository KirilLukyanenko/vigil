using System.Data;
using Dapper;
using Npgsql;

namespace Vigil.Ledger;

/// <summary>Settings of the periodic check, section <c>Ledger:Reconciliation</c>.</summary>
public sealed record ReconciliationOptions
{
    /// <summary>How often the ledger is checked, by one replica for all of them.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often each replica reads the shared result and looks whether a check is due.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the check recomputes everything from the whole journal.</summary>
    public TimeSpan FullInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>After a full check failed: how long the incremental ones go on before it is tried again.</summary>
    public TimeSpan FullRetryInterval { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan FullTimeout { get; init; } = ReconciliationReport.FullTimeout;
}

public sealed record ReconciliationRun(ReconciliationReport Report, bool Full);

/// <summary>
/// The periodic check (ADR-012). One replica runs it for all of them. It reads what was committed since the previous
/// check and gives the same counts as <see cref="ReconciliationReport.RunAsync"/>; a full check runs rarely, and at
/// once when somebody edited the append-only journal.
/// </summary>
public sealed class Reconciler(NpgsqlDataSource dataSource, ReconciliationOptions options)
{
    internal const long LockKey = 0x5649_4749_4C5F_5243; // "VIGIL_RC"

    /// <summary>The result of the last check by any replica; null before the first one.</summary>
    public async Task<ReconciliationReport?> ReadLastAsync(CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        StateRow? last = await connection.QuerySingleOrDefaultAsync<StateRow>(new CommandDefinition(
            $"SELECT {StateColumns} FROM reconciliation_state WHERE checked_at IS NOT NULL", cancellationToken: ct));
        return last?.ToReport();
    }

    /// <summary>Runs a check if one is due and no other replica is running it; otherwise returns null.</summary>
    public async Task<ReconciliationRun?> RunIfDueAsync(CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        // A session lock taken before the transaction: inside it, the snapshot would be older than the lock.
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT pg_try_advisory_lock(@LockKey)", new { LockKey }, cancellationToken: ct)))
        {
            return null;
        }
        try
        {
            // The lock alone is not enough: replicas tick at different moments, so each would run its own check.
            Due due = await ReadDueAsync(connection, ct);
            return !due.Check ? null
                : due.Full ? new ReconciliationRun(await RunFullAsync(connection, due.JournalEdits, ct), Full: true)
                : new ReconciliationRun(await RunIncrementalAsync(connection, ct), Full: false);
        }
        finally
        {
            if (connection.State == ConnectionState.Open) // a broken connection has already lost its lock
            {
                await connection.ExecuteAsync("SELECT pg_advisory_unlock(@LockKey)", new { LockKey });
            }
        }
    }

    // The database's clock decides, not the pods' clocks. Half a tick of slack: a tick that comes a few milliseconds
    // early must not push the check a whole tick later.
    private Task<Due> ReadDueAsync(NpgsqlConnection connection, CancellationToken ct) =>
        connection.QuerySingleAsync<Due>(new CommandDefinition(
            """
            SELECT COALESCE(s.checked_at <= now() - @interval, true) AS Check,
                   s.snapshot IS NULL
                     OR ((s.full_checked_at <= now() - @fullInterval OR s.journal_edits <> j.edits)
                         AND (s.full_attempted_at < s.full_checked_at -- the last attempt succeeded
                              OR s.full_attempted_at <= now() - @fullRetryInterval))
                     AS Full,
                   j.edits AS JournalEdits
            FROM reconciliation_state s,
                 (SELECT sum(n_tup_upd + n_tup_del)::bigint AS edits FROM pg_stat_user_tables
                  WHERE relid IN ('postings'::regclass, 'journal_entries'::regclass)) j
            """,
            new
            {
                interval = options.Interval - options.Tick / 2,
                fullInterval = options.FullInterval,
                fullRetryInterval = options.FullRetryInterval,
            }, cancellationToken: ct));

    /// <param name="journalEdits">Read before this check's snapshot, so an edit it cannot see still counts as new next time.</param>
    private async Task<ReconciliationReport> RunFullAsync(NpgsqlConnection connection, long journalEdits, CancellationToken ct)
    {
        // Committed on its own: a full check that fails must not be retried on every tick.
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE reconciliation_state SET full_attempted_at = now()", cancellationToken: ct));

        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        DateTime now = await connection.ExecuteScalarAsync<DateTime>(new CommandDefinition("SELECT now()", transaction: tx, cancellationToken: ct));
        ReconciliationReport report = await ReconciliationReport.ComputeAsync(tx, now, options.FullTimeout, ct);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM reconciliation_balances;
            INSERT INTO reconciliation_balances (account_id, balance_minor)
                SELECT account_id, sum(amount_minor)::bigint FROM postings GROUP BY account_id;
            UPDATE reconciliation_state SET
                snapshot = pg_current_snapshot(),
                unbalanced_entries = @UnbalancedEntries,
                cached_balance_mismatches = @CachedBalanceMismatches,
                negative_cached_balances = @NegativeCachedBalances,
                settlements_without_reservation = @SettlementsWithoutReservation,
                negative_holds = @NegativeHolds,
                open_holds = @OpenHolds,
                checked_at = now(),
                full_checked_at = now(),
                journal_edits = @journalEdits;
            """,
            new
            {
                report.UnbalancedEntries,
                report.CachedBalanceMismatches,
                report.NegativeCachedBalances,
                report.SettlementsWithoutReservation,
                report.NegativeHolds,
                report.OpenHolds,
                journalEdits,
            }, tx, (int)options.FullTimeout.TotalSeconds, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return report;
    }

    /// <summary>
    /// Balances are compared for every account, against the journal sum carried forward, so a balance changed by hand
    /// is found although nothing was posted. The other counts are the previous ones plus what the new rows changed.
    /// </summary>
    private static async Task<ReconciliationReport> RunIncrementalAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        string snapshot = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT snapshot::text FROM reconciliation_state", transaction: tx, cancellationToken: ct))
            ?? throw new InvalidOperationException("An incremental check needs a full one first");

        await connection.ExecuteAsync(new CommandDefinition(
            $"""
            INSERT INTO reconciliation_balances AS b (account_id, balance_minor)
                SELECT account_id, sum(amount_minor)::bigint FROM postings WHERE {IsNew} GROUP BY account_id
            ON CONFLICT (account_id) DO UPDATE SET balance_minor = b.balance_minor + EXCLUDED.balance_minor
            """, new { snapshot }, tx, cancellationToken: ct));

        StateRow result = await connection.QuerySingleAsync<StateRow>(new CommandDefinition(
            $"""
            WITH new_entries AS MATERIALIZED (
                SELECT payment_id, operation = 'reserve' AS reserve FROM journal_entries WHERE {IsNew}),
            touched AS ( -- every entry with a new posting: did it balance before, does it balance now
                SELECT COALESCE(sum(amount_minor) FILTER (WHERE {IsOld("p")}), 0) <> 0 AS before, sum(amount_minor) <> 0 AS after
                FROM postings p WHERE entry_id IN (SELECT entry_id FROM postings WHERE {IsNew})
                GROUP BY entry_id, currency),
            settlements AS ( -- new captures and releases, by their reservation
                SELECT count(*) FILTER (WHERE r.payment_id IS NULL) AS orphaned, count(r.payment_id) FILTER (WHERE {IsOld("r")}) AS closing
                FROM new_entries n LEFT JOIN journal_entries r ON r.payment_id = n.payment_id AND r.operation = 'reserve'
                WHERE NOT n.reserve),
            reservations AS ( -- new reservations, by their settlement
                SELECT count(*) FILTER (WHERE s.payment_id IS NULL) AS opened, count(s.payment_id) FILTER (WHERE {IsOld("s")}) AS adopting
                FROM new_entries n LEFT JOIN journal_entries s ON s.payment_id = n.payment_id AND s.operation IN ('capture', 'release')
                WHERE n.reserve)
            UPDATE reconciliation_state SET
                snapshot = pg_current_snapshot(),
                unbalanced_entries = unbalanced_entries
                    + (SELECT count(*) FILTER (WHERE after) - count(*) FILTER (WHERE before) FROM touched),
                cached_balance_mismatches = (SELECT count(*) FROM accounts a LEFT JOIN reconciliation_balances b ON b.account_id = a.id
                    WHERE a.cached AND a.balance_minor <> COALESCE(b.balance_minor, 0)),
                negative_cached_balances = (SELECT count(*) FROM accounts WHERE cached AND balance_minor < 0),
                settlements_without_reservation = settlements_without_reservation
                    + (SELECT orphaned FROM settlements) - (SELECT adopting FROM reservations),
                negative_holds = (SELECT count(*) FROM accounts a JOIN reconciliation_balances b ON b.account_id = a.id
                    WHERE a.kind = 'holds' AND b.balance_minor < 0),
                open_holds = open_holds + (SELECT opened FROM reservations) - (SELECT closing FROM settlements),
                checked_at = now()
            RETURNING {StateColumns}
            """, new { snapshot }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return result.ToReport();
    }

    // New: committed after the previous check's snapshot. The first condition is for the index, the second is exact:
    // a transaction that was running at that snapshot has a low id and is still new.
    private const string IsNew =
        "(tx_id >= pg_snapshot_xmin(@snapshot::pg_snapshot) AND NOT pg_visible_in_snapshot(tx_id, @snapshot::pg_snapshot))";
    private static string IsOld(string row) =>
        $"({row}.tx_id IS NULL OR pg_visible_in_snapshot({row}.tx_id, @snapshot::pg_snapshot))";

    private const string StateColumns =
        """
        unbalanced_entries AS UnbalancedEntries, cached_balance_mismatches AS CachedBalanceMismatches,
        negative_cached_balances AS NegativeCachedBalances, settlements_without_reservation AS SettlementsWithoutReservation,
        negative_holds AS NegativeHolds, open_holds AS OpenHolds, checked_at AS CheckedAt
        """;

    private sealed record StateRow(long UnbalancedEntries, long CachedBalanceMismatches, long NegativeCachedBalances,
        long SettlementsWithoutReservation, long NegativeHolds, long OpenHolds, DateTime CheckedAt)
    {
        public ReconciliationReport ToReport() => new(UnbalancedEntries, CachedBalanceMismatches, NegativeCachedBalances,
            SettlementsWithoutReservation, NegativeHolds, OpenHolds, CheckedAt);
    }

    private sealed record Due(bool Check, bool Full, long JournalEdits);
}
