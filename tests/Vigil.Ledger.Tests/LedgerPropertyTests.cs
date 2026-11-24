using CsCheck;
using Xunit;

namespace Vigil.Ledger.Tests;

/// <summary>
/// Property: for any sequence of reserve, capture and release commands (valid or not, repeated or not), the real
/// ledger agrees with a ten-line in-memory model, and its invariants hold (ADR-002, ADR-011).
/// </summary>
public sealed class LedgerPropertyTests(PostgresFixture db)
{
    private abstract record Op;
    private sealed record Reserve(int Payer, int Payee, long Amount) : Op;
    private sealed record Capture(int Payment) : Op;
    private sealed record Release(int Payment) : Op;
    // Reserve exactly the payer's remaining balance plus Delta (-1, 0 or 1): random amounts almost never hit the
    // boundary, and an off-by-one overdraft bug survived until this case was added (found by a mutation check).
    private sealed record ReserveRemaining(int Payer, int Payee, int Delta) : Op;

    private const int Customers = 3;
    private const int Merchants = 2;
    private const long OpeningBalance = 50_000;

    private static readonly Gen<Op> OpGen = Gen.Frequency(
        (3, Gen.Select(Gen.Int[0, Customers - 1], Gen.Int[0, Customers + Merchants - 1], Gen.Long[1, 30_000],
            (payer, payee, amount) => (Op)new Reserve(payer, payee, amount))),
        (2, Gen.Int[0, 15].Select(i => (Op)new Capture(i))),
        (2, Gen.Int[0, 15].Select(i => (Op)new Release(i))),
        (1, Gen.Select(Gen.Int[0, Customers - 1], Gen.Int[0, Customers + Merchants - 1], Gen.Int[-1, 1],
            (payer, payee, delta) => (Op)new ReserveRemaining(payer, payee, delta))));

    [Fact]
    public async Task Any_command_sequence_keeps_the_ledger_consistent_with_the_model()
    {
        var helper = new LedgerStoreTests(db);
        await OpGen.Array[1, 25].SampleAsync(async ops =>
        {
            // Fresh accounts per sample: the journal is append-only, so samples never share state.
            var accounts = new Guid[Customers + Merchants];
            for (int i = 0; i < Customers; i++)
            {
                (accounts[i], _) = await helper.NewAccountsAsync(OpeningBalance);
            }
            for (int m = 0; m < Merchants; m++)
            {
                (_, accounts[Customers + m]) = await helper.NewAccountsAsync(0);
            }

            var balance = accounts.ToDictionary(a => a, a => Array.IndexOf(accounts, a) < Customers ? OpeningBalance : 0L);
            var payments = new List<(Guid Id, Guid Payer, Guid Payee, long Amount)>();
            var settled = new Dictionary<Guid, string>();

            foreach (Op raw in ops)
            {
                Op op = raw is ReserveRemaining rr
                    ? new Reserve(rr.Payer, rr.Payee, Math.Max(1, balance[accounts[rr.Payer]] + rr.Delta))
                    : raw;
                switch (op)
                {
                    case Reserve r:
                        Guid payer = accounts[r.Payer], payee = accounts[r.Payee], id = Guid.NewGuid();
                        bool shouldSucceed = payer != payee && balance[payer] >= r.Amount;
                        var outcome = await helper.InTx(tx => LedgerStore.ReserveAsync(tx, id, payer, payee, r.Amount, "PLN", default));
                        Assert.Equal(shouldSucceed, outcome is ReserveOutcome.Reserved);
                        if (shouldSucceed)
                        {
                            balance[payer] -= r.Amount;
                            payments.Add((id, payer, payee, r.Amount));
                        }
                        break;

                    case Capture or Release:
                        int index = op is Capture c ? c.Payment : ((Release)op).Payment;
                        string operation = op is Capture ? "capture" : "release";
                        if (index >= payments.Count)
                        {
                            await Assert.ThrowsAsync<LedgerConflictException>(() => helper.InTx(tx =>
                                operation == "capture" ? LedgerStore.CaptureAsync(tx, Guid.NewGuid(), default) : LedgerStore.ReleaseAsync(tx, Guid.NewGuid(), default)));
                            break;
                        }
                        var p = payments[index];
                        Task<Settlement> Run() => helper.InTx(tx =>
                            operation == "capture" ? LedgerStore.CaptureAsync(tx, p.Id, default) : LedgerStore.ReleaseAsync(tx, p.Id, default));

                        if (settled.TryGetValue(p.Id, out string? done) && done != operation)
                        {
                            await Assert.ThrowsAsync<LedgerConflictException>(Run);
                        }
                        else
                        {
                            await Run(); // first time, or a repeat of the same operation (no second posting)
                            if (!settled.ContainsKey(p.Id))
                            {
                                settled[p.Id] = operation;
                                balance[operation == "capture" ? p.Payee : p.Payer] += p.Amount;
                            }
                        }
                        break;
                }
            }

            foreach (Guid account in accounts)
            {
                Assert.Equal(balance[account], await helper.BalanceAsync(account));
            }
            ReconciliationReport report = await ReconciliationReport.RunAsync(db.DataSource, TimeProvider.System, default);
            Assert.True(report.Healthy, report.ToString());
        }, iter: 40, threads: 1);
    }
}
