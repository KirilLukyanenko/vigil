// The whole system locally with one command: dotnet run --project src/Vigil.AppHost
// Aspire is a development tool here; Kubernetes deployments use the Helm charts in deploy/ (ADR-009).

IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<KafkaServerResource> kafka = builder.AddKafka("kafka").WithKafkaUI();
IResourceBuilder<PostgresServerResource> postgres = builder.AddPostgres("postgres");
IResourceBuilder<PostgresDatabaseResource> paymentsDb = postgres.AddDatabase("paymentsdb");
IResourceBuilder<PostgresDatabaseResource> ledgerDb = postgres.AddDatabase("ledgerdb");
IResourceBuilder<PostgresDatabaseResource> casesDb = postgres.AddDatabase("casesdb");
IResourceBuilder<RedisResource> redis = builder.AddRedis("redis");

builder.AddDotnetProject("ledger", "../Vigil.Ledger/Vigil.Ledger.csproj")
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(ledgerDb).WaitFor(ledgerDb)
    .WithEnvironment("Kafka__EnsureTopics", "true")
    .WithEnvironment("Ledger__SeedDemoAccounts", "true");

builder.AddDotnetProject("risk", "../Vigil.Risk/Vigil.Risk.csproj")
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(redis).WaitFor(redis)
    .WithEnvironment("Kafka__EnsureTopics", "true");

builder.AddDotnetProject("payments", "../Vigil.Payments/Vigil.Payments.csproj")
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(paymentsDb).WaitFor(paymentsDb)
    .WithEnvironment("Kafka__EnsureTopics", "true")
    .WithExternalHttpEndpoints();

builder.AddDotnetProject("cases", "../Vigil.Cases/Vigil.Cases.csproj")
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(casesDb).WaitFor(casesDb)
    .WithEnvironment("Kafka__EnsureTopics", "true")
    .WithExternalHttpEndpoints();

await builder.Build().RunAsync();
