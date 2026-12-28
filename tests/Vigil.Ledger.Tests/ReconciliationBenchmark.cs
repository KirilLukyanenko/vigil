using System.Diagnostics;
using System.Globalization;
using Dapper;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Vigil.Ledger.Tests;

/// <summary>
/// The measurement behind ADR-012, about a minute long, so it runs only on request:
/// <c>dotnet run --project tests/Vigil.Ledger.Tests -c Release -- -explicit only -showliveoutput</c>.
/// Postgres has the lab's version and memory settings (deploy/platform/postgres/cluster.yaml).
/// </summary>
public sealed class ReconciliationBenchmark
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Explicit = true)]
    public async Task Cost_of_a_check_as_history_grows()
    {
        await using PostgreSqlContainer container = new PostgreSqlBuilder("postgres:18.6")
            .WithCommand("-c", "shared_buffers=256MB", "-c", "effective_cache_size=1GB", "-c", "max_wal_size=4GB")
            .WithCreateParameterModifier(p =>
            {
                p.HostConfig!.NanoCPUs = 4_000_000_000;
                p.HostConfig.Memory = 1536L * 1024 * 1024;
                p.HostConfig.ShmSize = 256L * 1024 * 1024;
            })
            .Build();
        await container.StartAsync(Ct);
        await using NpgsqlDataSource db = await PostgresFixture.CreateMigratedAsync(container.GetConnectionString());
        await ExecuteAsync(db,
            """
            INSERT INTO accounts (id, kind, currency, cached) SELECT md5('c' || i)::uuid, 'customer', 'PLN', true FROM generate_series(0, 4999) i;
            INSERT INTO accounts (id, kind, currency, cached) SELECT md5('m' || i)::uuid, 'merchant', 'PLN', false FROM generate_series(0, 19) i;
            INSERT INTO journal_entries (payment_id, operation) SELECT id, 'seed' FROM accounts WHERE kind = 'customer';
            INSERT INTO postings (entry_id, account_id, amount_minor, currency)
                SELECT e.id, a.id, a.amount, 'PLN' FROM journal_entries e
                CROSS JOIN LATERAL (VALUES (@funding, -100000000000), (e.payment_id, 100000000000)) a (id, amount);
            UPDATE accounts SET balance_minor = 100000000000 WHERE cached;
            """, new { funding = LedgerStore.FundingAccount("PLN") });

        var incremental = new Reconciler(db, new ReconciliationOptions { Interval = TimeSpan.Zero, FullInterval = TimeSpan.FromDays(1) });
        var full = new Reconciler(db, new ReconciliationOptions { Interval = TimeSpan.Zero, FullInterval = TimeSpan.Zero });
        int payments = 0;
        foreach (int target in (int[])[150_000, 600_000])
        {
            await PayAsync(db, payments, target);
            payments = target;
            await ExecuteAsync(db, "VACUUM ANALYZE");
            Print($"{await ScalarAsync(db, "SELECT count(*) FROM postings"):N0} postings, {await ScalarAsync(db, "SELECT count(*) FROM journal_entries"):N0} entries");

            await MeasureAsync(container, "read everything (old periodic check, GET /reconciliation)", 3, () => ReconciliationReport.RunAsync(db, TimeProvider.System, Ct));
            await MeasureAsync(container, "periodic full check (writes the checkpoint)", 1, async () => (await full.RunIfDueAsync(Ct))!.Report);
            await MeasureAsync(container, "incremental, nothing new", 5, async () => (await incremental.RunIfDueAsync(Ct))!.Report);
            for (int i = 0; i < 3; i++)
            {
                await PayAsync(db, payments, payments += 3_000);
                await MeasureAsync(container, "incremental, 30 s of 100 payments/s", 1, async () => (await incremental.RunIfDueAsync(Ct))!.Report);
            }
        }

        await LimitCpuAsync(container, "0.4");
        Print("0.4 CPU");
        await MeasureAsync(container, "read everything", 1, () => ReconciliationReport.RunAsync(db, TimeProvider.System, Ct));
        await PayAsync(db, payments, payments + 3_000);
        await MeasureAsync(container, "incremental, 30 s of 100 payments/s", 1, async () => (await incremental.RunIfDueAsync(Ct))!.Report);
    }

    /// <summary>Payments [from, to): each a reservation and, for 98 of 100, a capture or a release.</summary>
    private static Task PayAsync(NpgsqlDataSource db, int from, int to) => ExecuteAsync(db,
        """
        SET session_replication_role = replica; -- bulk load: the triggers would take most of the time
        INSERT INTO journal_entries (payment_id, operation, payee_account_id)
            SELECT md5('p' || i)::uuid, o.operation, CASE WHEN o.operation = 'reserve' THEN md5('m' || i % 20)::uuid END
            FROM generate_series(@from, @to - 1) i
            CROSS JOIN LATERAL (VALUES ('reserve', 0), (CASE WHEN i % 100 < 90 THEN 'capture' ELSE 'release' END, 20)) o (operation, later)
            WHERE o.operation = 'reserve' OR i % 100 < 98
            ORDER BY i + o.later;
        CREATE TEMP TABLE added AS
            SELECT e.id AS entry_id, a.account_id, a.amount_minor
            FROM generate_series(@from, @to - 1) i
            JOIN journal_entries e ON e.payment_id = md5('p' || i)::uuid
            CROSS JOIN LATERAL (SELECT 100 + (i::bigint * 7919) % 20000 AS amount, md5('c' || (i::bigint * 31) % 5000)::uuid AS payer) p
            CROSS JOIN LATERAL (VALUES
                (CASE WHEN e.operation = 'reserve' THEN p.payer ELSE @holds END, -p.amount),
                (CASE e.operation WHEN 'reserve' THEN @holds WHEN 'capture' THEN md5('m' || i % 20)::uuid ELSE p.payer END, p.amount)) a (account_id, amount_minor);
        INSERT INTO postings (entry_id, account_id, amount_minor, currency) SELECT entry_id, account_id, amount_minor, 'PLN' FROM added ORDER BY entry_id;
        UPDATE accounts a SET balance_minor = a.balance_minor + s.amount
            FROM (SELECT account_id, sum(amount_minor)::bigint AS amount FROM added GROUP BY account_id) s WHERE s.account_id = a.id AND a.cached;
        DROP TABLE added;
        RESET session_replication_role;
        """, new { from, to, holds = LedgerStore.HoldsAccount("PLN") });

    private static async Task MeasureAsync(PostgreSqlContainer container, string what, int times, Func<Task<ReconciliationReport>> check)
    {
        for (int i = 0; i < times; i++)
        {
            double cpu = await CpuSecondsAsync(container);
            long start = Stopwatch.GetTimestamp();
            ReconciliationReport report = await check();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            cpu = await CpuSecondsAsync(container) - cpu;
            Assert.True(report.Healthy, report.ToString());
            Print($"  {what}: {elapsed.TotalMilliseconds:N0} ms, {cpu:N2} CPU-seconds in the Postgres container");
        }
    }

    private static async Task<double> CpuSecondsAsync(PostgreSqlContainer container)
    {
        string stat = (await container.ExecAsync(["cat", "/sys/fs/cgroup/cpu.stat"], Ct)).Stdout;
        return long.Parse(stat.Split('\n')[0].Split(' ')[1], CultureInfo.InvariantCulture) / 1e6;
    }

    private static async Task LimitCpuAsync(PostgreSqlContainer container, string cpus)
    {
        using Process docker = Process.Start("docker", ["update", "--cpus", cpus, container.Id]);
        await docker.WaitForExitAsync(Ct);
        Assert.Equal(0, docker.ExitCode);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource db, string sql, object? parameters = null)
    {
        await using NpgsqlConnection c = await db.OpenConnectionAsync(Ct);
        await c.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: 300, cancellationToken: Ct));
    }

    private static async Task<long> ScalarAsync(NpgsqlDataSource db, string sql)
    {
        await using NpgsqlConnection c = await db.OpenConnectionAsync(Ct);
        return await c.ExecuteScalarAsync<long>(sql);
    }

    private static void Print(string line) => TestContext.Current.TestOutputHelper!.WriteLine(line);
}
