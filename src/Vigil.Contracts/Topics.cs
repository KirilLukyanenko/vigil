namespace Vigil.Contracts;

/// <summary>Topic names. Every message is keyed by the payer account id (ADR-004).</summary>
public static class Topics
{
    public const string PaymentsEvents = "payments.events.v1";
    public const string LedgerCommands = "ledger.commands.v1";
    public const string LedgerEvents = "ledger.events.v1";
    public const string RiskEvents = "risk.events.v1";
    public const string CasesEvents = "cases.events.v1";
    public const string AgentEvents = "agent.events.v1";

    public static IReadOnlyList<string> All { get; } =
        [PaymentsEvents, LedgerCommands, LedgerEvents, RiskEvents, CasesEvents, AgentEvents];

    /// <summary>Dead-letter topic for one consumer group reading one topic.</summary>
    public static string DeadLetter(string topic, string consumerGroup) => $"{topic}.{consumerGroup}.dlq";
}
