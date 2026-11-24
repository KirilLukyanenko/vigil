using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;
using Vigil.Contracts;
using Vigil.Messaging;
using Vigil.Risk;
using Vigil.ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

string redisConnection = builder.Configuration.GetConnectionString("redis")
    ?? throw new InvalidOperationException("ConnectionStrings:redis is not set");
ConfigurationOptions redisOptions = ConfigurationOptions.Parse(redisConnection);
redisOptions.AbortOnConnectFail = false; // keep retrying in the background instead of crashing at startup
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisOptions));
builder.Services.AddSingleton<RiskTelemetry>();
builder.Services.AddVigilMessaging(builder.Configuration, "risk");
builder.Services.AddKafkaConsumer<RiskHandler>(RiskHandler.ConsumerGroup, Topics.PaymentsEvents);
builder.Services.AddHealthChecks().AddCheck<RedisHealthCheck>("redis", tags: ["ready"]);

WebApplication app = builder.Build();
app.MapDefaultEndpoints();
app.MapGet("/rules", () => Results.Ok(new
{
    version = RiskRules.Version,
    reviewFrom = RiskRules.ReviewFrom,
    declineFrom = RiskRules.DeclineFrom,
}));

await app.RunAsync();

/// <summary>Ready only when Redis answers a PING.</summary>
internal sealed class RedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            TimeSpan latency = await redis.GetDatabase().PingAsync();
            return HealthCheckResult.Healthy($"ping {latency.TotalMilliseconds:F1} ms");
        }
        catch (RedisException ex)
        {
            return HealthCheckResult.Unhealthy("Redis is not reachable", ex);
        }
    }
}
