using System.Net.Http.Json;
using System.Text.Json;
using Vigil.Contracts;
using Vigil.Contracts.Agent.V1;
using Vigil.Contracts.Cases.V1;
using Vigil.Messaging;

namespace Vigil.Agent;

/// <summary>
/// Investigates each opened case once per prompt version and publishes the advice. Stateless: it asks the cases
/// service whether advice already exists (so a redelivered event costs no second model run) and what was spent
/// today (so the daily budget survives restarts).
/// </summary>
public sealed class AgentHandler(
    Investigator investigator,
    IHttpClientFactory http,
    MessagePublisher publisher,
    AgentOptions options,
    ILogger<AgentHandler> logger) : IMessageHandler
{
    public const string ConsumerGroup = "agent";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.Payload is not CaseOpened opened)
        {
            return;
        }
        HttpClient cases = http.CreateClient(InvestigationTools.CasesClient);
        CaseResponse? current = await cases.GetFromJsonAsync<CaseResponse>($"/cases/{opened.CaseId}", Json, ct);
        if (current is null || current.Case.Status != "open")
        {
            return; // closed before we got to it
        }
        if (current.Recommendations.Any(r => r.PromptVersion == options.PromptVersion))
        {
            return; // already advised with this prompt version
        }
        Spend? spend = await cases.GetFromJsonAsync<Spend>("/agent/spend", Json, ct);
        if (spend is not null && spend.TodayUsd >= options.DailyBudgetUsd)
        {
            logger.LogWarning("Daily agent budget of ${Budget} reached; case {CaseId} stays with analysts", options.DailyBudgetUsd, opened.CaseId);
            return;
        }

        CaseDto c = current.Case;
        Investigation run = await investigator.RunAsync(new CaseFacts(
            c.Id.ToString(), c.PaymentId.ToString(), c.PayerAccountId.ToString(), c.PayeeAccountId.ToString(),
            c.AmountMinor, c.Currency, c.Memo, c.RiskScore, c.RiskReasons), ct);

        var made = new RecommendationMade
        {
            CaseId = opened.CaseId,
            PaymentId = opened.PaymentId,
            PayerAccountId = opened.PayerAccountId,
            Recommendation = run.Advice?.Recommendation switch
            {
                "approve" => Recommendation.Approve,
                "decline" => Recommendation.Decline,
                _ => Recommendation.Escalate,
            },
            Confidence = run.Advice?.Confidence ?? 0,
            InjectionSuspected = run.Advice?.InjectionSuspected ?? false,
            Model = options.Model,
            PromptVersion = options.PromptVersion,
            InputTokens = run.InputTokens + run.CacheWriteTokens,
            OutputTokens = run.OutputTokens,
            CacheReadTokens = run.CacheReadTokens,
            CostUsd = run.CostUsd,
            LatencyMs = run.LatencyMs,
            ToolCalls = run.ToolCalls,
        };
        made.Reasons.AddRange(run.Advice?.Reasons ?? [$"investigation failed: {run.FailureReason}"]);
        made.Evidence.AddRange(run.Advice?.Evidence ?? []);

        await publisher.PublishAsync(Topics.AgentEvents, message.Envelope.Key, made,
            DemoAccounts.DeterministicGuid($"recommendation:{opened.CaseId}:{options.PromptVersion}"),
            message.Envelope.CorrelationId, ct);
        logger.LogInformation("Case {CaseId}: {Recommendation} ({Confidence:P0}), ${Cost:F4}, {Latency} ms, {Tools} tool calls",
            opened.CaseId, made.Recommendation, made.Confidence, run.CostUsd, run.LatencyMs, run.ToolCalls);
    }

    private sealed record CaseResponse(CaseDto Case, IReadOnlyList<RecommendationDto> Recommendations);

    private sealed record CaseDto(Guid Id, Guid PaymentId, Guid PayerAccountId, Guid PayeeAccountId, long AmountMinor,
        string Currency, string Memo, int RiskScore, string[] RiskReasons, string Status);

    private sealed record RecommendationDto(string PromptVersion);

    private sealed record Spend(double TodayUsd);
}
