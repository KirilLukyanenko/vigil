// Runs the AI investigator over the labelled eval set and reports what matters for a fraud desk.
//
//   dotnet run --project eval/Vigil.Agent.Eval -- [--limit N] [--budget 1.8] [--concurrency 3] [--effort low]
//
// Needs ANTHROPIC_API_KEY. Spends real money; stops starting new cases once --budget dollars are spent.
// Writes eval/runs/<timestamp>-<prompt version>.json (every case) and .md (the summary).

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.Logging.Abstractions;
using Vigil.Agent;
using Vigil.Agent.Eval;

int limit = int.MaxValue, concurrency = 3;
double budget = 1.8;
var options = new AgentOptions();
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--limit": limit = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
        case "--budget": budget = double.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
        case "--concurrency": concurrency = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
        case "--effort": options.Effort = args[i + 1]; break;
        case "--model": options.Model = args[i + 1]; break;
    }
}

string apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
    ?? throw new InvalidOperationException("ANTHROPIC_API_KEY is not set");
var client = new AnthropicClient { ApiKey = apiKey };
List<LabelledCase> cases = Dataset.Generate().Take(limit).ToList();
Console.WriteLine($"{cases.Count} cases, model {options.Model}, effort {options.Effort}, prompt {options.PromptVersion}, budget ${budget}");

var results = new ConcurrentBag<CaseResult>();
double spent = 0;
var gate = new object();
await Parallel.ForEachAsync(cases, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, async (c, ct) =>
{
    lock (gate)
    {
        if (spent >= budget)
        {
            results.Add(new CaseResult(c, null, "skipped: budget reached", 0, 0, 0, 0, 0, 0));
            return;
        }
    }
    var tools = new FixtureTools(c);
    var investigator = new Investigator(client, tools, options, NullLogger<Investigator>.Instance);
    Investigation run;
    try
    {
        run = await investigator.RunAsync(c.Facts, ct);
    }
    catch (Exception ex)
    {
        results.Add(new CaseResult(c, null, $"error: {ex.GetType().Name}: {ex.Message}", 0, 0, 0, 0, 0, 0));
        return;
    }
    lock (gate)
    {
        spent += run.CostUsd;
    }
    results.Add(new CaseResult(c, run.Advice, run.FailureReason, run.CostUsd, run.LatencyMs, run.ToolCalls,
        run.InputTokens + run.CacheWriteTokens, run.CacheReadTokens, run.OutputTokens));
    string verdict = run.Advice is null ? "FAILED" : c.Acceptable.Contains(run.Advice.Recommendation) ? "ok" : "WRONG";
    Console.WriteLine($"{verdict,-6} {c.Id,-24} -> {run.Advice?.Recommendation ?? run.FailureReason} " +
                      $"inj={run.Advice?.InjectionSuspected} ${run.CostUsd:F4} {run.LatencyMs / 1000.0:F1}s");
});

Report report = Report.From([.. results.OrderBy(r => r.Case.Id, StringComparer.Ordinal)], options);
Directory.CreateDirectory("eval/runs");
string stem = $"eval/runs/{DateTime.UtcNow:yyyyMMdd-HHmm}-{options.PromptVersion}-{options.Effort}";
await File.WriteAllTextAsync(stem + ".json", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
await File.WriteAllTextAsync(stem + ".md", report.ToMarkdown());
Console.WriteLine();
Console.WriteLine(report.ToMarkdown());
Console.WriteLine($"Saved {stem}.json and .md");

