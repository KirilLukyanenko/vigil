using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigil.Contracts;

namespace Vigil.Messaging;

/// <summary>Handles one message. Implementations must be idempotent (use <see cref="Inbox"/>).</summary>
public interface IMessageHandler
{
    Task HandleAsync(IncomingMessage message, CancellationToken ct);
}

public sealed record ConsumerRegistration(string GroupId, IReadOnlyList<string> Topics, Type HandlerType);

/// <summary>
/// Consumes the registered topics and calls the handler once per message, in partition order.
/// A failing message is retried in place with backoff (keeping per-account order), then sent to
/// <c>&lt;topic&gt;.&lt;group&gt;.dlq</c> with the error in headers. Offsets are stored only after the handler
/// finishes, so a crash means redelivery, never loss.
/// </summary>
public sealed class KafkaConsumerService(
    ConsumerRegistration registration,
    MessagingOptions options,
    IServiceScopeFactory scopes,
    IProducer<string, byte[]> producer,
    MessagingTelemetry telemetry,
    ILogger<KafkaConsumerService> logger) : BackgroundService
{
    private const int MaxAttempts = 5;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => ConsumeLoopAsync(stoppingToken), stoppingToken,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task ConsumeLoopAsync(CancellationToken ct)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            GroupId = registration.GroupId,
            ClientId = $"{options.ServiceName}-{Environment.MachineName}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = true,
            EnableAutoOffsetStore = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            IsolationLevel = IsolationLevel.ReadCommitted,
        };
        using IConsumer<string, byte[]> consumer = new ConsumerBuilder<string, byte[]>(config)
            .SetErrorHandler((_, e) => logger.LogWarning("Kafka consumer error: {Reason}", e.Reason))
            .Build();
        consumer.Subscribe(registration.Topics);
        logger.LogInformation("Consumer group {Group} subscribed to {Topics}", registration.GroupId, string.Join(", ", registration.Topics));

        try
        {
            while (!ct.IsCancellationRequested)
            {
                ConsumeResult<string, byte[]> result;
                try
                {
                    result = consumer.Consume(ct);
                }
                catch (ConsumeException ex)
                {
                    logger.LogWarning(ex, "Consume failed");
                    continue;
                }
                await ProcessAsync(result, ct);
                consumer.StoreOffset(result);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            consumer.Close(); // commits stored offsets and leaves the group cleanly
        }
    }

    private async Task ProcessAsync(ConsumeResult<string, byte[]> result, CancellationToken ct)
    {
        Envelope? envelope = Envelope.FromHeaders(result.Message.Key, result.Message.Headers ?? []);
        IMessage? payload = envelope is null ? null : MessageTypes.Parse(envelope.Type, result.Message.Value);
        if (envelope is null || payload is null)
        {
            await DeadLetterAsync(result, "unparseable", "Missing envelope headers or unknown ce_type", ct);
            return;
        }

        var message = new IncomingMessage(envelope, payload, result.Topic, result.Partition.Value, result.Offset.Value);
        using Activity? activity = MessagingTelemetry.StartConsume(message, registration.GroupId);
        using IDisposable? scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["MessageId"] = envelope.MessageId,
            ["CorrelationId"] = envelope.CorrelationId,
            ["MessageType"] = envelope.Type,
        });
        long started = Stopwatch.GetTimestamp();

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using AsyncServiceScope serviceScope = scopes.CreateAsyncScope();
                var handler = (IMessageHandler)serviceScope.ServiceProvider.GetRequiredService(registration.HandlerType);
                await handler.HandleAsync(message, ct);
                Record("handled");
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (attempt >= MaxAttempts)
                {
                    logger.LogError(ex, "Message failed {Attempts} times; dead-lettering", attempt);
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    await DeadLetterAsync(result, ex.GetType().Name, ex.Message, ct);
                    Record("dead_lettered");
                    return;
                }
                logger.LogWarning(ex, "Message failed on attempt {Attempt}; retrying", attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, 100 * Math.Pow(2, attempt))), ct);
            }
        }

        void Record(string outcome)
        {
            var tags = new TagList { { "topic", result.Topic }, { "type", envelope.Type }, { "outcome", outcome } };
            telemetry.Handled.Add(1, tags);
            telemetry.HandleDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        }
    }

    private async Task DeadLetterAsync(ConsumeResult<string, byte[]> result, string errorType, string error, CancellationToken ct)
    {
        Headers headers = result.Message.Headers ?? [];
        headers.Add("dlq_error_type", Encoding.UTF8.GetBytes(errorType));
        headers.Add("dlq_error", Encoding.UTF8.GetBytes(error.Length > 1000 ? error[..1000] : error));
        headers.Add("dlq_source", Encoding.UTF8.GetBytes($"{result.Topic}/{result.Partition.Value}/{result.Offset.Value}"));
        await producer.ProduceAsync(Topics.DeadLetter(result.Topic, registration.GroupId), new Message<string, byte[]>
        {
            Key = result.Message.Key,
            Value = result.Message.Value,
            Headers = headers,
        }, ct);
        telemetry.DeadLettered.Add(1, new TagList { { "topic", result.Topic } });
    }
}
