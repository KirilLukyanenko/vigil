using Anthropic;
using Vigil.Agent;
using Vigil.Contracts;
using Vigil.Messaging;
using Vigil.ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

AgentOptions options = builder.Configuration.GetSection("Agent").Get<AgentOptions>() ?? new AgentOptions();
builder.Services.AddSingleton(options);
builder.Services.AddHttpClient(InvestigationTools.PaymentsClient, c =>
    c.BaseAddress = new Uri(builder.Configuration["services:payments:http:0"] ?? "http://payments:8080"));
builder.Services.AddHttpClient(InvestigationTools.CasesClient, c =>
    c.BaseAddress = new Uri(builder.Configuration["services:cases:http:0"] ?? "http://cases:8080"));
builder.Services.AddVigilMessaging(builder.Configuration, "agent");

// No key, no investigations: cases simply wait for analysts. Nothing else depends on the agent (ADR-006).
string? apiKey = builder.Configuration["Anthropic:ApiKey"];
bool enabled = !string.IsNullOrWhiteSpace(apiKey);
if (enabled)
{
    builder.Services.AddSingleton(new AnthropicClient { ApiKey = apiKey });
    builder.Services.AddSingleton<IInvestigationTools, InvestigationTools>();
    builder.Services.AddScoped<Investigator>();
    builder.Services.AddKafkaConsumer<AgentHandler>(AgentHandler.ConsumerGroup, Topics.CasesEvents);
}

WebApplication app = builder.Build();
if (!enabled)
{
    app.Logger.LogWarning("Anthropic:ApiKey is not set: the investigator is off and cases go to analysts only");
}
app.MapDefaultEndpoints();
app.MapGet("/agent", () => Results.Ok(new { enabled, options.Model, options.Effort, options.PromptVersion, options.DailyBudgetUsd }));

await app.RunAsync();
