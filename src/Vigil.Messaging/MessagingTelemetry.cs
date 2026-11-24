using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Vigil.Messaging;

/// <summary>Traces and metrics of the messaging layer.</summary>
public sealed class MessagingTelemetry : IDisposable
{
    public const string Name = "Vigil.Messaging";

    public static readonly ActivitySource ActivitySource = new(Name);

    private readonly Meter _meter;

    public MessagingTelemetry(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(Name);
        Handled = _meter.CreateCounter<long>("vigil.messaging.handled", description: "Messages handled by consumers, by outcome");
        HandleDuration = _meter.CreateHistogram<double>("vigil.messaging.handle.duration", unit: "s");
        DeadLettered = _meter.CreateCounter<long>("vigil.messaging.dead_lettered", description: "Messages sent to a dead-letter topic");
        OutboxPublished = _meter.CreateCounter<long>("vigil.outbox.published");
        OutboxLag = _meter.CreateHistogram<double>("vigil.outbox.lag", unit: "s", description: "Time from commit to publish");
    }

    public Counter<long> Handled { get; }
    public Histogram<double> HandleDuration { get; }
    public Counter<long> DeadLettered { get; }
    public Counter<long> OutboxPublished { get; }
    public Histogram<double> OutboxLag { get; }

    /// <summary>Starts a consumer span that continues the producer's trace from the <c>traceparent</c> header.</summary>
    public static Activity? StartConsume(IncomingMessage message, string consumerGroup)
    {
        ActivityContext.TryParse(message.Envelope.TraceParent, null, out ActivityContext parent);
        Activity? activity = ActivitySource.StartActivity($"process {message.Topic}", ActivityKind.Consumer, parent);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.destination.name", message.Topic);
        activity?.SetTag("messaging.consumer.group.name", consumerGroup);
        activity?.SetTag("messaging.message.id", message.Envelope.MessageId.ToString());
        activity?.SetTag("messaging.kafka.message.key", message.Envelope.Key);
        activity?.SetTag("vigil.message.type", message.Envelope.Type);
        activity?.SetTag("vigil.correlation_id", message.Envelope.CorrelationId);
        return activity;
    }

    public void Dispose() => _meter.Dispose();
}
