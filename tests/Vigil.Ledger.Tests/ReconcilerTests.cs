using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Vigil.Ledger.Tests;

/// <summary>The periodic check (ADR-012): cheap, run by one replica, and as strict as the full one.</summary>
public sealed class ReconcilerTests(PostgresFixture fixture) : IAsyncLifetime
{
    // Always due, and never full again after the first run, so these tests see what the incremental check finds.
    private static readonly ReconciliationOptions IncrementalOnly = new()
    {
        Interval = TimeSpan.Zero,
        FullInterval = TimeSpan.FromDays(1),
    };

    private NpgsqlDataSource _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _db = await fixture.CreateDatabaseAsync();

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task First_check_is_full_and_the_next_ones_are_incremental()
    {
        var reconciler = new Reconciler(_db, IncrementalOnly);
        Assert.Null(await reconciler.ReadLastAsync(Ct));

        Assert.True((await reconciler.RunIfDueAsync(Ct))!.Full);
        Assert.False((await reconciler.RunIfDueAsync(Ct))!.Full);
        Assert.True((await reconciler.ReadLastAsync(Ct))!.Healthy);
    }

    [Fact]
    public async Task Balance_changed_by_hand_is_found_without_any_new_posting()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        (Guid other, _) = await NewAccountsAsync(10_000);
        var reconciler = new Reconciler(_db, IncrementalOnly);
        await reconciler.RunIfDueAsync(Ct);

        await ExecuteAsync("UPDATE accounts SET balance_minor = balance_minor + 500 WHERE id IN (@payer, @other)", new { payer, other });
        ReconciliationRun found = (await reconciler.RunIfDueAsync(Ct))!;
        Assert.False(found.Full);
        Assert.Equal(2, found.Report.CachedBalanceMismatches);
        Assert.False(found.Report.Healthy);

        // The wrong balance does not become the new normal, also not when payments keep changing it.
        await InTx(tx => LedgerStore.ReserveAsync(tx, Guid.NewGuid(), payer, merchant, 100, "PLN", Ct));
        Assert.Equal(2, (await reconciler.RunIfDueAsync(Ct))!.Report.CachedBalanceMismatches);

        await ExecuteAsync("UPDATE accounts SET balance_minor = balance_minor - 500 WHERE id IN (@payer, @other)", new { payer, other });
        Assert.True((await reconciler.RunIfDueAsync(Ct))!.Report.Healthy);
    }

    [Fact]
    public async Task Only_one_replica_does_the_work()
    {
        ReconciliationOptions options = new(); // production intervals
        Reconciler[] replicas = [.. Enumerable.Range(0, 4).Select(_ => new Reconciler(_db, options))];

        var runs = await Task.WhenAll(replicas.Select(r => r.RunIfDueAsync(Ct)));
        Assert.Single(runs, r => r is not null);

        // Replicas tick at different moments. Whoever comes later in the same interval has nothing to do either.
        foreach (Reconciler replica in replicas)
        {
            Assert.Null(await replica.RunIfDueAsync(Ct));
        }

        // 30 seconds later the next check is due, again once.
        await ExecuteAsync("UPDATE reconciliation_state SET checked_at = checked_at - interval '30 seconds'");
        runs = await Task.WhenAll(replicas.Select(r => r.RunIfDueAsync(Ct)));
        Assert.Single(runs, r => r is { Full: false });
        Assert.Equal(3, runs.Count(r => r is null));
    }

    [Fact]
    public async Task A_replica_does_not_wait_for_a_check_that_is_running_elsewhere()
    {
        var reconciler = new Reconciler(_db, IncrementalOnly);
        await using (NpgsqlConnection running = await _db.OpenConnectionAsync(Ct))
        {
            await running.ExecuteAsync("SELECT pg_advisory_lock(@LockKey)", new { Reconciler.LockKey });
            Assert.Null(await reconciler.RunIfDueAsync(Ct));
            await running.ExecuteAsync("SELECT pg_advisory_unlock(@LockKey)", new { Reconciler.LockKey });
        }
        Assert.NotNull(await reconciler.RunIfDueAsync(Ct));
        Assert.NotNull(await reconciler.RunIfDueAsync(Ct)); // the lock was given back
    }

    [Fact]
    public async Task Transaction_that_commits_after_a_later_one_is_not_lost()
    {
        (Guid slowPayer, Guid merchant) = await NewAccountsAsync(10_000);
        (Guid fastPayer, _) = await NewAccountsAsync(10_000);
        var reconciler = new Reconciler(_db, IncrementalOnly);
        await reconciler.RunIfDueAsync(Ct);

        await using NpgsqlConnection slow = await _db.OpenConnectionAsync(Ct);
        await using NpgsqlTransaction slowTx = await slow.BeginTransactionAsync(Ct);
        await LedgerStore.ReserveAsync(slowTx, Guid.NewGuid(), slowPayer, merchant, 300, "PLN", Ct); // gets the lower ids
        await InTx(tx => LedgerStore.ReserveAsync(tx, Guid.NewGuid(), fastPayer, merchant, 200, "PLN", Ct));
        Assert.Equal(1, (await reconciler.RunIfDueAsync(Ct))!.Report.OpenHolds);

        await slowTx.CommitAsync(Ct);
        ReconciliationReport report = (await reconciler.RunIfDueAsync(Ct))!.Report;
        Assert.True(report.Healthy, report.ToString());
        Assert.Equal(2, report.OpenHolds);
    }

    [Fact]
    public async Task Incremental_counts_equal_the_full_ones_under_concurrent_payments()
    {
        var payers = new List<Guid>();
        Guid merchant = Guid.Empty;
        for (int i = 0; i < 8; i++)
        {
            (Guid payer, merchant) = await NewAccountsAsync(1_000_000);
            payers.Add(payer);
        }
        var reconciler = new Reconciler(_db, IncrementalOnly);
        await reconciler.RunIfDueAsync(Ct);

        Task payments = Task.WhenAll(payers.Select((payer, seed) => Task.Run(async () =>
        {
            var random = new Random(seed);
            var open = new List<Guid>();
            for (int i = 0; i < 60; i++)
            {
                if (open.Count == 0 || random.Next(2) == 0)
                {
                    Guid id = Guid.NewGuid();
                    await InTx(tx => LedgerStore.ReserveAsync(tx, id, payer, merchant, random.Next(1, 5_000), "PLN", Ct));
                    open.Add(id);
                    continue;
                }
                int index = random.Next(open.Count);
                Guid payment = open[index];
                open.RemoveAt(index);
                bool capture = random.Next(2) == 0;
                await InTx(tx => capture ? LedgerStore.CaptureAsync(tx, payment, Ct) : LedgerStore.ReleaseAsync(tx, payment, Ct));
            }
        }, Ct)));

        int during = 0;
        while (!payments.IsCompleted)
        {
            ReconciliationRun run = (await reconciler.RunIfDueAsync(Ct))!;
            Assert.False(run.Full);
            Assert.True(run.Report.Healthy, run.Report.ToString());
            during++;
        }
        await payments;
        Assert.True(during > 3, $"only {during} checks ran during the payments");

        await AssertSameAsFullAsync(reconciler);
    }

    [Fact]
    public async Task Broken_entries_are_counted_like_the_full_check_counts_them_and_clear_when_corrected()
    {
        (Guid payer, _) = await NewAccountsAsync(10_000);
        var reconciler = new Reconciler(_db, IncrementalOnly);
        await reconciler.RunIfDueAsync(Ct);

        // Past the triggers, as a superuser could: an unbalanced settlement of a payment that was never reserved.
        Guid payment = Guid.NewGuid();
        await ExecuteAsync(
            """
            SET session_replication_role = replica;
            WITH e AS (INSERT INTO journal_entries (payment_id, operation) VALUES (@payment, 'capture') RETURNING id)
            INSERT INTO postings (entry_id, account_id, amount_minor, currency) SELECT id, @holds, -700, 'PLN' FROM e;
            RESET session_replication_role;
            """, new { payment, holds = LedgerStore.HoldsAccount("PLN") });
        ReconciliationReport report = await AssertSameAsFullAsync(reconciler);
        Assert.Equal((1, 1, 1), (report.UnbalancedEntries, report.SettlementsWithoutReservation, report.NegativeHolds));
        report = await AssertSameAsFullAsync(reconciler); // still there when nothing new was written
        Assert.Equal((1, 1, 1), (report.UnbalancedEntries, report.SettlementsWithoutReservation, report.NegativeHolds));

        await ExecuteAsync(
            """
            SET session_replication_role = replica;
            INSERT INTO postings (entry_id, account_id, amount_minor, currency)
                SELECT id, @holds, 700, 'PLN' FROM journal_entries WHERE payment_id = @payment;
            INSERT INTO journal_entries (payment_id, operation, payee_account_id) VALUES (@payment, 'reserve', @payer);
            RESET session_replication_role;
            """, new { payment, payer, holds = LedgerStore.HoldsAccount("PLN") });
        report = await AssertSameAsFullAsync(reconciler);
        Assert.True(report.Healthy, report.ToString());
        Assert.Equal(0, report.OpenHolds);
    }

    [Fact]
    public async Task Editing_the_journal_past_its_triggers_starts_a_full_check()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        await InTx(tx => LedgerStore.ReserveAsync(tx, Guid.NewGuid(), payer, merchant, 100, "PLN", Ct));
        var reconciler = new Reconciler(_db, IncrementalOnly);
        await reconciler.RunIfDueAsync(Ct);
        Assert.False((await reconciler.RunIfDueAsync(Ct))!.Full);

        await ExecuteAsync(
            """
            SET session_replication_role = replica;
            UPDATE postings SET amount_minor = -1 WHERE account_id = @payer AND amount_minor = -100;
            SELECT pg_stat_force_next_flush();
            RESET session_replication_role;
            """, new { payer });

        ReconciliationRun run = (await reconciler.RunIfDueAsync(Ct))!;
        for (int i = 0; i < 100 && !run.Full; i++) // Postgres publishes its counters with a short delay
        {
            await Task.Delay(100, Ct);
            run = (await reconciler.RunIfDueAsync(Ct))!;
        }
        Assert.True(run.Full);
        Assert.Equal((1, 1), (run.Report.UnbalancedEntries, run.Report.CachedBalanceMismatches));
        Assert.False((await reconciler.RunIfDueAsync(Ct))!.Full); // once per edit, not from now on
    }

    [Fact]
    public async Task After_a_failed_full_check_the_incremental_ones_go_on()
    {
        var reconciler = new Reconciler(_db, new ReconciliationOptions { Interval = TimeSpan.Zero, FullInterval = TimeSpan.FromHours(1) });
        await reconciler.RunIfDueAsync(Ct);
        await ExecuteAsync("UPDATE reconciliation_state SET full_checked_at = now() - interval '2 hours', full_attempted_at = now() - interval '1 minute'");
        Assert.False((await reconciler.RunIfDueAsync(Ct))!.Full);

        await ExecuteAsync("UPDATE reconciliation_state SET full_attempted_at = now() - interval '11 minutes'");
        Assert.True((await reconciler.RunIfDueAsync(Ct))!.Full);
    }

    [Fact]
    public async Task Every_replica_exports_the_finding_and_every_replica_clears_it()
    {
        (Guid payer, _) = await NewAccountsAsync(10_000);
        ReconciliationOptions options = IncrementalOnly with { Tick = TimeSpan.FromMilliseconds(50) };
        await using var first = new Replica(_db, options);
        // Never due after the first check: this one only shows what the other replica found.
        await using var second = new Replica(_db, options with { Interval = TimeSpan.FromDays(1) });
        await first.StartAsync();
        await second.StartAsync();

        await ExecuteAsync("UPDATE accounts SET balance_minor = balance_minor + 500 WHERE id = @payer", new { payer });
        await WaitForAsync(() => first.Mismatches() == 1 && second.Mismatches() == 1);

        await ExecuteAsync("UPDATE accounts SET balance_minor = balance_minor - 500 WHERE id = @payer", new { payer });
        await WaitForAsync(() => first.Mismatches() == 0 && second.Mismatches() == 0);
    }

    private async Task<ReconciliationReport> AssertSameAsFullAsync(Reconciler reconciler)
    {
        ReconciliationRun run = (await reconciler.RunIfDueAsync(Ct))!;
        Assert.False(run.Full);
        ReconciliationReport full = await ReconciliationReport.RunAsync(_db, TimeProvider.System, Ct);
        Assert.Equal(full, run.Report with { CheckedAt = full.CheckedAt });
        Assert.Equal(run.Report, await reconciler.ReadLastAsync(Ct));
        return run.Report;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(50, Ct);
        }
        Assert.True(condition());
    }

    private async Task<(Guid Payer, Guid Merchant)> NewAccountsAsync(long balance)
    {
        Guid payer = Guid.NewGuid(), merchant = Guid.NewGuid();
        await InTx(async tx =>
        {
            await LedgerStore.CreateAccountAsync(tx, payer, AccountKind.Customer, "PLN", Ct);
            await LedgerStore.CreateAccountAsync(tx, merchant, AccountKind.Merchant, "PLN", Ct);
            return await LedgerStore.FundAsync(tx, payer, balance, "PLN", Ct);
        });
        return (payer, merchant);
    }

    private async Task<T> InTx<T>(Func<NpgsqlTransaction, Task<T>> work)
    {
        await using NpgsqlConnection c = await _db.OpenConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await c.BeginTransactionAsync(Ct);
        T result = await work(tx);
        await tx.CommitAsync(Ct);
        return result;
    }

    private async Task ExecuteAsync(string sql, object? parameters = null)
    {
        await using NpgsqlConnection c = await _db.OpenConnectionAsync(Ct);
        await c.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: Ct));
    }

    /// <summary>One ledger pod's reconciliation service, with its gauges read as an exporter would.</summary>
    private sealed class Replica : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        private readonly ReconciliationService _service;
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _values = new();

        public Replica(NpgsqlDataSource db, ReconciliationOptions options)
        {
            var meters = _services.GetRequiredService<IMeterFactory>();
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == meters)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => _values[instrument.Name] = value);
            _listener.Start();
            _service = new ReconciliationService(new Reconciler(db, options), options, TimeProvider.System, meters,
                NullLogger<ReconciliationService>.Instance);
        }

        public Task StartAsync() => _service.StartAsync(Ct);

        public long Mismatches()
        {
            _listener.RecordObservableInstruments();
            return _values.GetValueOrDefault("vigil.ledger.cached_balance_mismatches");
        }

        public async ValueTask DisposeAsync()
        {
            await _service.StopAsync(CancellationToken.None);
            _service.Dispose();
            _listener.Dispose();
            await _services.DisposeAsync();
        }
    }
}
