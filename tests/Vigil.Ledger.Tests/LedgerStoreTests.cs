using Dapper;
using Npgsql;
using Xunit;

namespace Vigil.Ledger.Tests;

/// <summary>The ledger's guarantees against a real Postgres: what the code promises and what the database enforces.</summary>
public sealed class LedgerStoreTests(PostgresFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reserve_capture_moves_money_from_payer_to_payee()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        Guid payment = Guid.NewGuid();

        var reserved = await InTx(tx => LedgerStore.ReserveAsync(tx, payment, payer, merchant, 2_500, "PLN", Ct));
        Assert.IsType<ReserveOutcome.Reserved>(reserved);
        Assert.Equal(7_500, await BalanceAsync(payer));

        await InTx(tx => LedgerStore.CaptureAsync(tx, payment, Ct));
        Assert.Equal(7_500, await BalanceAsync(payer));
        Assert.Equal(2_500, await BalanceAsync(merchant));
    }

    [Fact]
    public async Task Release_returns_the_reserved_amount()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        Guid payment = Guid.NewGuid();
        await InTx(tx => LedgerStore.ReserveAsync(tx, payment, payer, merchant, 4_000, "PLN", Ct));

        await InTx(tx => LedgerStore.ReleaseAsync(tx, payment, Ct));

        Assert.Equal(10_000, await BalanceAsync(payer));
        Assert.Equal(0, await BalanceAsync(merchant));
    }

    [Theory]
    [InlineData(10_001, "insufficient_funds")]
    [InlineData(0, "invalid_amount")]
    public async Task Reserve_refuses_what_the_payer_cannot_cover(long amount, string reason)
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);

        var outcome = await InTx(tx => LedgerStore.ReserveAsync(tx, Guid.NewGuid(), payer, merchant, amount, "PLN", Ct));

        Assert.Equal(reason, Assert.IsType<ReserveOutcome.Failed>(outcome).Reason);
        Assert.Equal(10_000, await BalanceAsync(payer));
    }

    [Fact]
    public async Task Repeated_commands_post_once()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        Guid payment = Guid.NewGuid();

        await InTx(tx => LedgerStore.ReserveAsync(tx, payment, payer, merchant, 1_000, "PLN", Ct));
        await InTx(tx => LedgerStore.ReserveAsync(tx, payment, payer, merchant, 1_000, "PLN", Ct));
        await InTx(tx => LedgerStore.CaptureAsync(tx, payment, Ct));
        await InTx(tx => LedgerStore.CaptureAsync(tx, payment, Ct));

        Assert.Equal(9_000, await BalanceAsync(payer));
        Assert.Equal(1_000, await BalanceAsync(merchant));
    }

    [Fact]
    public async Task Capture_after_release_is_a_conflict()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        Guid payment = Guid.NewGuid();
        await InTx(tx => LedgerStore.ReserveAsync(tx, payment, payer, merchant, 1_000, "PLN", Ct));
        await InTx(tx => LedgerStore.ReleaseAsync(tx, payment, Ct));

        await Assert.ThrowsAsync<LedgerConflictException>(() => InTx(tx => LedgerStore.CaptureAsync(tx, payment, Ct)));
        await Assert.ThrowsAsync<LedgerConflictException>(() => InTx(tx => LedgerStore.CaptureAsync(tx, Guid.NewGuid(), Ct)));
    }

    [Fact]
    public async Task Database_rejects_an_unbalanced_entry_even_if_code_is_wrong()
    {
        (Guid payer, _) = await NewAccountsAsync(10_000);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => InTx(async tx =>
        {
            long entry = await tx.Connection!.ExecuteScalarAsync<long>(
                "INSERT INTO journal_entries (payment_id, operation) VALUES (@id, 'reserve') RETURNING id", new { id = Guid.NewGuid() }, tx);
            await tx.Connection!.ExecuteAsync(
                "INSERT INTO postings (entry_id, account_id, amount_minor, currency) VALUES (@entry, @payer, -500, 'PLN')", new { entry, payer }, tx);
            return 0;
        }));
        Assert.Contains("unbalanced", ex.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Database_forbids_editing_the_journal()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);
        await InTx(tx => LedgerStore.ReserveAsync(tx, Guid.NewGuid(), payer, merchant, 100, "PLN", Ct));

        await using NpgsqlConnection c = await db.DataSource.OpenConnectionAsync(Ct);
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            c.ExecuteAsync("UPDATE postings SET amount_minor = 1 WHERE account_id = @payer", new { payer }));
        Assert.Contains("append-only", ex.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_reservations_never_overdraw()
    {
        (Guid payer, Guid merchant) = await NewAccountsAsync(10_000);

        // 20 parallel reservations of 1 000 against 10 000: exactly 10 may succeed.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            InTx(tx => LedgerStore.ReserveAsync(tx, Guid.NewGuid(), payer, merchant, 1_000, "PLN", Ct))));

        Assert.Equal(10, outcomes.Count(o => o is ReserveOutcome.Reserved));
        Assert.Equal(0, await BalanceAsync(payer));
        Assert.True((await ReconciliationReport.RunAsync(db.DataSource, TimeProvider.System, Ct)).Healthy);
    }

    [Fact]
    public async Task Bulk_funding_is_balanced_and_runs_once_per_customer()
    {
        Guid[] customers = [.. Enumerable.Range(0, 50).Select(_ => Guid.NewGuid())];

        int first = await InTx(tx => LedgerStore.FundManyAsync(tx, customers, 7_000, "PLN", Ct));
        int second = await InTx(tx => LedgerStore.FundManyAsync(tx, customers, 7_000, "PLN", Ct));

        Assert.Equal(50, first);
        Assert.Equal(0, second);
        Assert.Equal(7_000, await BalanceAsync(customers[17]));
        Assert.True((await ReconciliationReport.RunAsync(db.DataSource, TimeProvider.System, Ct)).Healthy);
    }

    internal async Task<(Guid Payer, Guid Merchant)> NewAccountsAsync(long balance)
    {
        Guid payer = Guid.NewGuid(), merchant = Guid.NewGuid();
        await InTx(async tx =>
        {
            await LedgerStore.CreateAccountAsync(tx, payer, AccountKind.Customer, "PLN", Ct);
            await LedgerStore.CreateAccountAsync(tx, merchant, AccountKind.Merchant, "PLN", Ct);
            return balance > 0 && await LedgerStore.FundAsync(tx, payer, balance, "PLN", Ct);
        });
        return (payer, merchant);
    }

    internal async Task<long> BalanceAsync(Guid account)
    {
        await using NpgsqlConnection c = await db.DataSource.OpenConnectionAsync(Ct);
        return await c.ExecuteScalarAsync<long>(
            "SELECT COALESCE(sum(amount_minor), 0) FROM postings WHERE account_id = @account", new { account });
    }

    internal async Task<T> InTx<T>(Func<NpgsqlTransaction, Task<T>> work)
    {
        await using NpgsqlConnection c = await db.DataSource.OpenConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await c.BeginTransactionAsync(Ct);
        T result = await work(tx);
        await tx.CommitAsync(Ct);
        return result;
    }
}
