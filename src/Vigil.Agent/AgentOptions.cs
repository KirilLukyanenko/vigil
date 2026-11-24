namespace Vigil.Agent;

/// <summary>Configuration under <c>Agent:</c>. Every run records the model and prompt version it used.</summary>
public sealed class AgentOptions
{
    /// <summary>Claude model id. Change it only after a shadow comparison on recorded cases (ADR-006).</summary>
    public string Model { get; set; } = "claude-opus-5-5";

    /// <summary>low | medium | high. Investigations are short and tool-driven; start low and measure.</summary>
    public string Effort { get; set; } = "low";

    /// <summary>Bumped whenever the system prompt, tools or output schema change.</summary>
    public string PromptVersion { get; set; } = Prompts.Version;

    public int MaxTurns { get; set; } = 6;

    /// <summary>Hard stop for the day (UTC), from spend recorded by the cases service.</summary>
    public double DailyBudgetUsd { get; set; } = 2.0;

    /// <summary>Price per million tokens, USD. Defaults are Claude Opus 5.5 list prices (checked 2026-11-24).</summary>
    public double InputPerMillion { get; set; } = 4.0;
    public double OutputPerMillion { get; set; } = 20.0;
    public double CacheReadPerMillion { get; set; } = 0.20;
    public double CacheWritePerMillion { get; set; } = 5.0;

    public double Cost(long input, long output, long cacheRead, long cacheWrite) =>
        (input * InputPerMillion + output * OutputPerMillion + cacheRead * CacheReadPerMillion + cacheWrite * CacheWritePerMillion) / 1_000_000;
}
