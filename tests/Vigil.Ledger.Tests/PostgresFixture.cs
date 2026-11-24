using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Vigil.Ledger;
using Vigil.Messaging;
using Xunit;

[assembly: AssemblyFixture(typeof(Vigil.Ledger.Tests.PostgresFixture))]

namespace Vigil.Ledger.Tests;

/// <summary>One real Postgres for the test run, with the ledger's migrations applied.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        await Migrator.RunAsync(DataSource, [typeof(Outbox).Assembly, typeof(LedgerStore).Assembly],
            NullLogger.Instance, CancellationToken.None);
        await using NpgsqlConnection c = await DataSource.OpenConnectionAsync();
        await using NpgsqlTransaction tx = await c.BeginTransactionAsync();
        await LedgerStore.EnsureSystemAccountsAsync(tx, "PLN", CancellationToken.None);
        await tx.CommitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }
}
