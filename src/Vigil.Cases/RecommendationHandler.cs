using Dapper;
using Npgsql;
using Vigil.Contracts.Agent.V1;
using Vigil.Messaging;

namespace Vigil.Cases;

/// <summary>Stores the investigator's advice next to the case. It never changes the case's status (ADR-006).</summary>
public sealed class RecommendationHandler(NpgsqlDataSource dataSource) : IMessageHandler
{
    public const string ConsumerGroup = "cases-agent";

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.Payload is not RecommendationMade r)
        {
            return;
        }
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
        if (!await Inbox.TryMarkHandledAsync(tx, ConsumerGroup, message.Envelope.MessageId, ct))
        {
            return;
        }
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO recommendations (case_id, prompt_version, recommendation, confidence, reasons, evidence,
                injection_suspected, model, input_tokens, output_tokens, cache_read_tokens, cost_usd, latency_ms, tool_calls)
            VALUES (@CaseId, @PromptVersion, @Recommendation, @Confidence, @Reasons, @Evidence, @InjectionSuspected,
                @Model, @InputTokens, @OutputTokens, @CacheReadTokens, @CostUsd, @LatencyMs, @ToolCalls)
            ON CONFLICT (case_id, prompt_version) DO NOTHING
            """, new
            {
                CaseId = Guid.Parse(r.CaseId),
                r.PromptVersion,
                Recommendation = r.Recommendation switch
                {
                    Recommendation.Approve => "approve",
                    Recommendation.Decline => "decline",
                    _ => "escalate",
                },
                r.Confidence,
                Reasons = r.Reasons.ToArray(),
                Evidence = r.Evidence.ToArray(),
                r.InjectionSuspected,
                r.Model,
                r.InputTokens,
                r.OutputTokens,
                r.CacheReadTokens,
                r.CostUsd,
                r.LatencyMs,
                r.ToolCalls,
            }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }
}
