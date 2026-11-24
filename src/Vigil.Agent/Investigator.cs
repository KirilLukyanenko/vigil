using System.Diagnostics;
using Anthropic;
using Anthropic.Models.Messages;

namespace Vigil.Agent;

public sealed record Investigation(
    Advice? Advice, string? FailureReason, long InputTokens, long OutputTokens, long CacheReadTokens,
    long CacheWriteTokens, double CostUsd, int LatencyMs, int ToolCalls);

/// <summary>
/// One investigation: a tool-use loop on the Messages API. We host the loop ourselves because the agent runs
/// inside the cluster next to the data, with read-only tools and no sandbox to manage (ADR-006).
/// </summary>
public sealed class Investigator(AnthropicClient client, IInvestigationTools tools, AgentOptions options, ILogger<Investigator> logger)
{
    public static readonly ActivitySource Activity = new("Vigil.Agent");

    public async Task<Investigation> RunAsync(CaseFacts facts, CancellationToken ct)
    {
        using Activity? span = Activity.StartActivity("investigate case");
        span?.SetTag("gen_ai.system", "anthropic");
        span?.SetTag("gen_ai.request.model", options.Model);
        span?.SetTag("vigil.case_id", facts.CaseId);
        span?.SetTag("vigil.prompt_version", options.PromptVersion);

        long started = Stopwatch.GetTimestamp();
        long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
        int toolCalls = 0;
        List<MessageParam> messages = [new UserMessageParam { Content = Prompts.CaseBrief(facts) }];

        Investigation Done(Advice? advice, string? failure)
        {
            double cost = options.Cost(input, output, cacheRead, cacheWrite);
            span?.SetTag("gen_ai.usage.input_tokens", input);
            span?.SetTag("gen_ai.usage.output_tokens", output);
            span?.SetTag("vigil.cost_usd", cost);
            span?.SetTag("vigil.outcome", advice?.Recommendation ?? "failed");
            return new Investigation(advice, failure, input, output, cacheRead, cacheWrite, cost,
                (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, toolCalls);
        }

        for (int turn = 0; turn < options.MaxTurns; turn++)
        {
            Message response = await client.Messages.Create(new MessageCreateParams
            {
                Model = options.Model,
                MaxTokens = 16000,
                System = new List<TextBlockParam>
                {
                    new() { Text = Prompts.System, CacheControl = new CacheControlEphemeral() },
                },
                Tools = [.. InvestigationTools.Definitions],
                Messages = messages,
                OutputConfig = new OutputConfig
                {
                    Effort = options.Effort switch { "high" => Effort.High, "medium" => Effort.Medium, _ => Effort.Low },
                    Format = new JsonOutputFormat { Schema = Prompts.OutputSchema() },
                },
            }, ct);

            input += response.Usage.InputTokens;
            output += response.Usage.OutputTokens;
            cacheRead += response.Usage.CacheReadInputTokens ?? 0;
            cacheWrite += response.Usage.CacheCreationInputTokens ?? 0;

            if (response.StopReason == "refusal")
            {
                return Done(null, "model refused");
            }

            List<ContentBlockParam> assistant = [];
            List<ContentBlockParam> results = [];
            string text = "";
            foreach (ContentBlock block in response.Content)
            {
                if (block.TryPickText(out TextBlock? t))
                {
                    assistant.Add(new TextBlockParam { Text = t.Text });
                    text += t.Text;
                }
                else if (block.TryPickThinking(out ThinkingBlock? thinking))
                {
                    assistant.Add(new ThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                }
                else if (block.TryPickRedactedThinking(out RedactedThinkingBlock? redacted))
                {
                    assistant.Add(new RedactedThinkingBlockParam { Data = redacted.Data });
                }
                else if (block.TryPickToolUse(out ToolUseBlock? use))
                {
                    assistant.Add(new ToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input });
                    toolCalls++;
                    string result = await tools.RunAsync(use.Name, use.Input, ct);
                    results.Add(new ToolResultBlockParam { ToolUseID = use.ID, Content = result });
                }
            }

            if (results.Count == 0)
            {
                Advice? advice = AdviceParser.TryParse(text);
                if (advice is null)
                {
                    logger.LogWarning("Case {CaseId}: answer did not match the schema", facts.CaseId);
                }
                return Done(advice, advice is null ? "answer did not match the schema" : null);
            }
            messages.Add(new AssistantMessageParam { Content = assistant });
            messages.Add(new UserMessageParam { Content = results });
        }
        return Done(null, $"no answer within {options.MaxTurns} turns");
    }
}
