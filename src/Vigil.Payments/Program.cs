using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Vigil.Contracts;
using Vigil.Messaging;
using Vigil.Payments;
using Vigil.ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddOpenApi();

NpgsqlDataSource dataSource = NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("paymentsdb")
    ?? throw new InvalidOperationException("ConnectionStrings:paymentsdb is not set"));
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton(builder.Configuration.GetSection("Payments").Get<PaymentsOptions>() ?? new PaymentsOptions());
builder.Services.AddSingleton<PaymentsTelemetry>();
builder.Services.AddVigilMessaging(builder.Configuration, "payments");
builder.Services.AddOutbox();
builder.Services.AddKafkaConsumer<PaymentEventHandler>(PaymentEventHandler.ConsumerGroup,
    Topics.LedgerEvents, Topics.RiskEvents, Topics.CasesEvents);
builder.Services.AddHostedService<ReviewDeadlineSweeper>();
builder.Services.AddHealthChecks().AddAsyncCheck("paymentsdb", async ct =>
{
    await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
    return HealthCheckResult.Healthy();
}, ["ready"]);

WebApplication app = builder.Build();
await Migrator.RunAsync(dataSource, [typeof(Outbox).Assembly, typeof(PaymentSaga).Assembly], app.Logger, app.Lifetime.ApplicationStopping);

app.MapOpenApi();
app.MapDefaultEndpoints();
app.MapPaymentsApi();

await app.RunAsync();
