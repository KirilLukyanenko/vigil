using Dapper;
using Npgsql;
using Vigil.Contracts;

namespace Vigil.Ledger;

public enum AccountKind { Customer, Merchant, Holds, Funding }

public abstract record ReserveOutcome
{
    public sealed record Reserved(long EntryId, long AmountMinor, string Currency) : ReserveOutcome;
    public sealed record Failed(string Reason) : ReserveOutcome;
}

public sealed record Settlement(long EntryId, Guid PayerAccountId, long AmountMinor, string Currency);

/// <summary>Raised for states that cannot happen in a correct flow; the message goes to the dead-letter topic.</summary>
public sealed class LedgerConflictException(string message) : Exception(message);

/// <summary>
/// The ledger's operations. Every method runs inside the caller's transaction, which also holds the inbox and
/// outbox rows, so a message's effects commit or roll back together (ADR-002, ADR-003).
/// </summary>
public static class LedgerStore
{
    public static Guid HoldsAccount(string currency) => DemoAccounts.DeterministicGuid($"vigil-holds-{currency}");
    public static Guid FundingAccount(string currency) => DemoAccounts.DeterministicGuid($"vigil-funding-{currency}");

    public static async Task EnsureSystemAccountsAsync(NpgsqlTransaction tx, string currency, CancellationToken ct)
    {
        await CreateAccountAsync(tx, HoldsAccount(currency), AccountKind.Holds, currency, ct);
        await CreateAccountAsync(tx, FundingAccount(currency), AccountKind.Funding, currency, ct);
    }

    public static Task CreateAccountAsync(NpgsqlTransaction tx, Guid id, AccountKind kind, string currency, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(new CommandDefinition(
            "INSERT INTO accounts (id, kind, currency, cached) VALUES (@id, @kind, @currency, @cached) ON CONFLICT (id) DO NOTHING",
            new { id, kind = Kind(kind), currency, cached = kind == AccountKind.Customer }, tx, cancellationToken: ct));

    /// <summary>Funds a customer from the funding account once (operation "seed", keyed by the account id).</summary>
    public static async Task<bool> FundAsync(NpgsqlTransaction tx, Guid customer, long amountMinor, string currency, CancellationToken ct)
    {
        long? entryId = await TryInsertEntryAsync(tx, customer, "seed", payee: null, ct);
        if (entryId is null)
        {
            return false;
        }
        await LockCustomerAsync(tx, customer, ct);
        await PostAsync(tx, entryId.Value, FundingAccount(currency), -amountMinor, currency, ct);
        await PostAsync(tx, entryId.Value, customer, amountMinor, currency, ct);
        return true;
    }

    /// <summary>
    /// Creates and funds many customers in one statement (startup seeding must stay fast enough for the
    /// Kubernetes startup probe). Same journal shape as <see cref="FundAsync"/>; customers already funded are skipped.
    /// </summary>
    public static async Task<int> FundManyAsync(NpgsqlTransaction tx, IReadOnlyList<Guid> customers, long amountMinor, string currency, CancellationToken ct)
    {
        Guid[] ids = [.. customers];
        await tx.Connection!.ExecuteAsync(new CommandDefinition(
            "INSERT INTO accounts (id, kind, currency, cached) SELECT unnest(@ids), 'customer', @currency, true ON CONFLICT (id) DO NOTHING",
            new { ids, currency }, tx, cancellationToken: ct));
        return await tx.Connection!.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            WITH need AS (
                SELECT a.id FROM accounts a
                WHERE a.id = ANY(@ids)
                  AND NOT EXISTS (SELECT 1 FROM journal_entries e WHERE e.payment_id = a.id AND e.operation = 'seed')),
            entries AS (
                INSERT INTO journal_entries (payment_id, operation) SELECT id, 'seed' FROM need RETURNING id, payment_id),
            debits AS (
                INSERT INTO postings (entry_id, account_id, amount_minor, currency) SELECT id, @funding, -@amountMinor, @currency FROM entries),
            credits AS (
                INSERT INTO postings (entry_id, account_id, amount_minor, currency) SELECT id, payment_id, @amountMinor, @currency FROM entries),
            balances AS (
                UPDATE accounts SET balance_minor = balance_minor + @amountMinor, version = version + 1
                WHERE id IN (SELECT payment_id FROM entries) RETURNING 1)
            SELECT count(*) FROM balances
            """, new { ids, funding = FundingAccount(currency), amountMinor, currency }, tx, cancellationToken: ct));
    }

    /// <summary>Moves the amount from the payer to holds, if the payer can cover it.</summary>
    public static async Task<ReserveOutcome> ReserveAsync(
        NpgsqlTransaction tx, Guid paymentId, Guid payer, Guid payee, long amountMinor, string currency, CancellationToken ct)
    {
        Settlement? existing = await FindReservationAsync(tx, paymentId, ct);
        if (existing is not null)
        {
            // The same payment asked twice under different message ids: answer the same way.
            return new ReserveOutcome.Reserved(existing.EntryId, existing.AmountMinor, existing.Currency);
        }
        if (amountMinor <= 0)
        {
            return new ReserveOutcome.Failed("invalid_amount");
        }

        // Lock the payer row: the balance check and the debit must see the same balance (ADR-004 single writer
        // makes contention rare; the lock makes it correct regardless).
        Account? payerAccount = await LockCustomerAsync(tx, payer, ct);
        if (payerAccount is null || payerAccount.Kind != "customer")
        {
            return new ReserveOutcome.Failed("account_not_found");
        }
        Account? payeeAccount = await GetAsync(tx, payee, ct);
        if (payeeAccount is null || payeeAccount.Kind is not ("customer" or "merchant") || payee == payer)
        {
            return new ReserveOutcome.Failed("payee_not_found");
        }
        if (payerAccount.Currency != currency || payeeAccount.Currency != currency)
        {
            return new ReserveOutcome.Failed("currency_mismatch");
        }
        if (payerAccount.BalanceMinor < amountMinor)
        {
            return new ReserveOutcome.Failed("insufficient_funds");
        }

        long entryId = (await TryInsertEntryAsync(tx, paymentId, "reserve", payee, ct))!.Value;
        await PostAsync(tx, entryId, payer, -amountMinor, currency, ct);
        await PostAsync(tx, entryId, HoldsAccount(currency), amountMinor, currency, ct);
        return new ReserveOutcome.Reserved(entryId, amountMinor, currency);
    }

    /// <summary>Moves the reserved amount from holds to the payee recorded on the reservation.</summary>
    public static Task<Settlement> CaptureAsync(NpgsqlTransaction tx, Guid paymentId, CancellationToken ct) =>
        SettleAsync(tx, paymentId, "capture", ct);

    /// <summary>Returns the reserved amount from holds to the payer.</summary>
    public static Task<Settlement> ReleaseAsync(NpgsqlTransaction tx, Guid paymentId, CancellationToken ct) =>
        SettleAsync(tx, paymentId, "release", ct);

    private static async Task<Settlement> SettleAsync(NpgsqlTransaction tx, Guid paymentId, string operation, CancellationToken ct)
    {
        Settlement reservation = await FindReservationAsync(tx, paymentId, ct)
            ?? throw new LedgerConflictException($"{operation} for payment {paymentId} without a reservation");

        SettledEntry? settled = await tx.Connection!.QuerySingleOrDefaultAsync<SettledEntry>(new CommandDefinition(
            "SELECT id, operation FROM journal_entries WHERE payment_id = @paymentId AND operation IN ('capture', 'release')",
            new { paymentId }, tx, cancellationToken: ct));
        if (settled is not null)
        {
            return settled.Operation == operation
                ? reservation with { EntryId = settled.Id } // repeated command: same answer, no second posting
                : throw new LedgerConflictException($"payment {paymentId} is already settled by {settled.Operation}, cannot {operation}");
        }

        Guid target = operation == "capture"
            ? await tx.Connection!.ExecuteScalarAsync<Guid>(new CommandDefinition(
                "SELECT payee_account_id FROM journal_entries WHERE payment_id = @paymentId AND operation = 'reserve'",
                new { paymentId }, tx, cancellationToken: ct))
            : reservation.PayerAccountId;

        await LockCustomerAsync(tx, target, ct); // no-op for merchants: they have no cached balance
        long entryId = (await TryInsertEntryAsync(tx, paymentId, operation, payee: null, ct))!.Value;
        await PostAsync(tx, entryId, HoldsAccount(reservation.Currency), -reservation.AmountMinor, reservation.Currency, ct);
        await PostAsync(tx, entryId, target, reservation.AmountMinor, reservation.Currency, ct);
        return reservation with { EntryId = entryId };
    }

    private static Task<Settlement?> FindReservationAsync(NpgsqlTransaction tx, Guid paymentId, CancellationToken ct) =>
        tx.Connection!.QuerySingleOrDefaultAsync<Settlement>(new CommandDefinition(
            """
            SELECT e.id AS EntryId, p.account_id AS PayerAccountId, -p.amount_minor AS AmountMinor, p.currency AS Currency
            FROM journal_entries e JOIN postings p ON p.entry_id = e.id AND p.amount_minor < 0
            WHERE e.payment_id = @paymentId AND e.operation = 'reserve'
            """, new { paymentId }, tx, cancellationToken: ct));

    private static async Task<long?> TryInsertEntryAsync(NpgsqlTransaction tx, Guid paymentId, string operation, Guid? payee, CancellationToken ct) =>
        await tx.Connection!.ExecuteScalarAsync<long?>(new CommandDefinition(
            """
            INSERT INTO journal_entries (payment_id, operation, payee_account_id) VALUES (@paymentId, @operation, @payee)
            ON CONFLICT (payment_id, operation) DO NOTHING RETURNING id
            """, new { paymentId, operation, payee }, tx, cancellationToken: ct));

    private static async Task PostAsync(NpgsqlTransaction tx, long entryId, Guid account, long amountMinor, string currency, CancellationToken ct)
    {
        await tx.Connection!.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO postings (entry_id, account_id, amount_minor, currency) VALUES (@entryId, @account, @amountMinor, @currency);
            UPDATE accounts SET balance_minor = balance_minor + @amountMinor, version = version + 1 WHERE id = @account AND cached;
            """, new { entryId, account, amountMinor, currency }, tx, cancellationToken: ct));
    }

    private static Task<Account?> LockCustomerAsync(NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        tx.Connection!.QuerySingleOrDefaultAsync<Account>(new CommandDefinition(
            "SELECT id, kind, currency, balance_minor AS BalanceMinor FROM accounts WHERE id = @id FOR UPDATE",
            new { id }, tx, cancellationToken: ct));

    private static Task<Account?> GetAsync(NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        tx.Connection!.QuerySingleOrDefaultAsync<Account>(new CommandDefinition(
            "SELECT id, kind, currency, balance_minor AS BalanceMinor FROM accounts WHERE id = @id",
            new { id }, tx, cancellationToken: ct));

    private static string Kind(AccountKind kind) => kind.ToString().ToLowerInvariant();

    private sealed record Account(Guid Id, string Kind, string Currency, long BalanceMinor);

    private sealed record SettledEntry(long Id, string Operation);
}
