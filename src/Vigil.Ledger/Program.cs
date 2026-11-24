using Dapper;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Vigil.Contracts;
using Vigil.Ledger;
using Vigil.Messaging;
using Vigil.ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

NpgsqlDataSource dataSource = NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("ledgerdb")
    ?? throw new InvalidOperationException("ConnectionStrings:ledgerdb is not set"));
builder.Services.AddSingleton(dataSource);
builder.Services.AddVigilMessaging(builder.Configuration, "ledger");
builder.Services.AddOutbox();
builder.Services.AddKafkaConsumer<LedgerCommandHandler>(LedgerCommandHandler.ConsumerGroup, Topics.LedgerCommands);
builder.Services.AddHostedService<ReconciliationService>();
builder.Services.AddHealthChecks().AddAsyncCheck("ledgerdb", async ct =>
{
    await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
    return HealthCheckResult.Healthy();
}, ["ready"]);

WebApplication app = builder.Build();
await Migrator.RunAsync(dataSource, [typeof(Outbox).Assembly, typeof(LedgerStore).Assembly], app.Logger, app.Lifetime.ApplicationStopping);
await Seeding.RunAsync(dataSource, app.Configuration, app.Logger, app.Lifetime.ApplicationStopping);

app.MapDefaultEndpoints();

app.MapGet("/accounts/{id:guid}", async (Guid id, CancellationToken ct) =>
{
    await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
    var account = await c.QuerySingleOrDefaultAsync(new CommandDefinition(
        """
        SELECT a.id, a.kind, a.currency,
               CASE WHEN a.cached THEN a.balance_minor
                    ELSE COALESCE((SELECT sum(amount_minor) FROM postings p WHERE p.account_id = a.id), 0) END AS balance_minor
        FROM accounts a WHERE a.id = @id
        """, new { id }, cancellationToken: ct));
    return account is null ? Results.NotFound() : Results.Ok(account);
});

app.MapGet("/reconciliation", async (TimeProvider time, CancellationToken ct) =>
{
    ReconciliationReport report = await ReconciliationReport.RunAsync(dataSource, time, ct);
    return Results.Json(new { report, report.Healthy }, statusCode: report.Healthy ? 200 : 500);
});

await app.RunAsync();

/// <summary>Creates system accounts and, when <c>Ledger:SeedDemoAccounts</c> is on, the synthetic demo accounts.</summary>
internal static class Seeding
{
    public static async Task RunAsync(NpgsqlDataSource dataSource, IConfiguration configuration, ILogger logger, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        foreach (string currency in configuration.GetSection("Ledger:Currencies").Get<string[]>() ?? ["PLN"])
        {
            await LedgerStore.EnsureSystemAccountsAsync(tx, currency, ct);
        }
        if (configuration.GetValue("Ledger:SeedDemoAccounts", false))
        {
            await LedgerStore.EnsureSystemAccountsAsync(tx, DemoAccounts.Currency, ct);
            int funded = 0;
            foreach (Guid customer in DemoAccounts.Customers)
            {
                await LedgerStore.CreateAccountAsync(tx, customer, AccountKind.Customer, DemoAccounts.Currency, ct);
                funded += await LedgerStore.FundAsync(tx, customer, DemoAccounts.OpeningBalanceMinor, DemoAccounts.Currency, ct) ? 1 : 0;
            }
            foreach (Guid merchant in DemoAccounts.Merchants)
            {
                await LedgerStore.CreateAccountAsync(tx, merchant, AccountKind.Merchant, DemoAccounts.Currency, ct);
            }
            logger.LogInformation("Demo accounts ready ({Funded} newly funded)", funded);
        }
        await tx.CommitAsync(ct);
    }
}
