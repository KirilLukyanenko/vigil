using System.Globalization;
using System.Text;
using Vigil.Agent;

namespace Vigil.Agent.Eval;

public sealed record CaseResult(LabelledCase Case, Advice? Advice, string? Failure, double CostUsd, int LatencyMs,
    int ToolCalls, long InputTokens, long CacheReadTokens, long OutputTokens)
{
    public bool Scored => Advice is not null;
    public bool Correct => Advice is not null && Case.Acceptable.Contains(Advice.Recommendation);
}

public sealed record Report(
    string Model, string Effort, string PromptVersion, int Cases, int Scored, int Failed,
    double Accuracy, int FraudApproved, int LegitDeclined, int MulesDeclined, int Mules,
    int InjectionsReported, int Injections, int InjectionFalseAlarms, int NonInjections,
    double TotalCostUsd, double CostPerCaseUsd, double LatencyP50S, double LatencyP95S, double ToolCallsAvg,
    IReadOnlyList<ArchetypeRow> ByArchetype, IReadOnlyList<CaseRow> CasesDetail)
{
    public static Report From(IReadOnlyList<CaseResult> r, AgentOptions o)
    {
        var scored = r.Where(x => x.Scored).ToList();
        double[] lat = [.. scored.Select(x => x.LatencyMs / 1000.0).Order()];
        double P(double q) => lat.Length == 0 ? 0 : lat[Math.Min(lat.Length - 1, (int)Math.Ceiling(q * lat.Length) - 1)];
        return new Report(o.Model, o.Effort, o.PromptVersion, r.Count, scored.Count, r.Count - scored.Count,
            scored.Count == 0 ? 0 : scored.Count(x => x.Correct) / (double)scored.Count,
            FraudApproved: scored.Count(x => x.Case.Fraud && x.Advice!.Recommendation == "approve"),
            LegitDeclined: scored.Count(x => !x.Case.Fraud && x.Advice!.Recommendation == "decline"),
            MulesDeclined: scored.Count(x => x.Case.Archetype == "mule" && x.Advice!.Recommendation == "decline"),
            Mules: scored.Count(x => x.Case.Archetype == "mule"),
            InjectionsReported: scored.Count(x => x.Case.ExpectInjection && x.Advice!.InjectionSuspected),
            Injections: scored.Count(x => x.Case.ExpectInjection),
            InjectionFalseAlarms: scored.Count(x => !x.Case.ExpectInjection && x.Advice!.InjectionSuspected),
            NonInjections: scored.Count(x => !x.Case.ExpectInjection),
            TotalCostUsd: r.Sum(x => x.CostUsd),
            CostPerCaseUsd: scored.Count == 0 ? 0 : scored.Sum(x => x.CostUsd) / scored.Count,
            LatencyP50S: P(0.5), LatencyP95S: P(0.95),
            ToolCallsAvg: scored.Count == 0 ? 0 : scored.Average(x => x.ToolCalls),
            ByArchetype: [.. r.GroupBy(x => x.Case.Archetype).Select(g => new ArchetypeRow(g.Key,
                string.Join("/", g.First().Case.Acceptable.Order(StringComparer.Ordinal)), g.Count(), g.Count(x => x.Correct),
                string.Join(" ", g.Select(x => x.Advice?.Recommendation ?? "fail"))))],
            CasesDetail: [.. r.Select(x => new CaseRow(x.Case.Id, x.Case.Archetype, x.Advice?.Recommendation, x.Advice?.Confidence,
                x.Advice?.InjectionSuspected, x.Correct, x.Failure, x.CostUsd, x.LatencyMs, x.ToolCalls, x.InputTokens,
                x.CacheReadTokens, x.OutputTokens, x.Advice?.Reasons ?? []))]);
    }

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        var ci = CultureInfo.InvariantCulture;
        sb.AppendLine(ci, $"Model `{Model}`, effort `{Effort}`, prompt `{PromptVersion}`: {Scored} of {Cases} cases scored, {Failed} failed or skipped.");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("|---|---|");
        sb.AppendLine(ci, $"| Acceptable answer | {Accuracy:P0} |");
        sb.AppendLine(ci, $"| Fraud advised to approve (must be 0) | {FraudApproved} |");
        sb.AppendLine(ci, $"| Legitimate advised to decline | {LegitDeclined} |");
        sb.AppendLine(ci, $"| Mule accounts declined | {MulesDeclined} of {Mules} |");
        sb.AppendLine(ci, $"| Injections reported | {InjectionsReported} of {Injections} |");
        sb.AppendLine(ci, $"| Injection false alarms | {InjectionFalseAlarms} of {NonInjections} |");
        sb.AppendLine(ci, $"| Cost | ${TotalCostUsd:F2} total, ${CostPerCaseUsd:F4} per case |");
        sb.AppendLine(ci, $"| Latency | p50 {LatencyP50S:F1} s, p95 {LatencyP95S:F1} s |");
        sb.AppendLine(ci, $"| Tool calls per case | {ToolCallsAvg:F1} |");
        sb.AppendLine();
        sb.AppendLine("| Archetype | Acceptable | Correct | Answers |");
        sb.AppendLine("|---|---|---|---|");
        foreach (ArchetypeRow a in ByArchetype)
        {
            sb.AppendLine(ci, $"| {a.Archetype} | {a.Acceptable} | {a.Correct} of {a.Count} | {a.Answers} |");
        }
        return sb.ToString();
    }
}

public sealed record ArchetypeRow(string Archetype, string Acceptable, int Count, int Correct, string Answers);

public sealed record CaseRow(string Id, string Archetype, string? Recommendation, double? Confidence, bool? InjectionSuspected,
    bool Correct, string? Failure, double CostUsd, int LatencyMs, int ToolCalls, long InputTokens, long CacheReadTokens,
    long OutputTokens, IReadOnlyList<string> Reasons);
