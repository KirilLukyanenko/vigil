using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Vigil.Cases;
using Vigil.Contracts;
using Vigil.Messaging;
using Vigil.ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddOpenApi();

NpgsqlDataSource dataSource = NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("casesdb")
    ?? throw new InvalidOperationException("ConnectionStrings:casesdb is not set"));
builder.Services.AddSingleton(dataSource);
builder.Services.AddVigilMessaging(builder.Configuration, "cases");
builder.Services.AddOutbox();
builder.Services.AddKafkaConsumer<CaseHandler>(CaseHandler.ConsumerGroup, Topics.PaymentsEvents);
builder.Services.AddKafkaConsumer<RecommendationHandler>(RecommendationHandler.ConsumerGroup, Topics.AgentEvents);
builder.Services.AddHealthChecks().AddAsyncCheck("casesdb", async ct =>
{
    await using NpgsqlConnection c = await dataSource.OpenConnectionAsync(ct);
    return HealthCheckResult.Healthy();
}, ["ready"]);

WebApplication app = builder.Build();
await Migrator.RunAsync(dataSource, [typeof(Outbox).Assembly, typeof(CaseHandler).Assembly], app.Logger, app.Lifetime.ApplicationStopping);

app.MapOpenApi();
app.MapDefaultEndpoints();
app.MapCasesApi();

await app.RunAsync();
