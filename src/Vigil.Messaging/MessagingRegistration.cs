using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigil.Contracts;

namespace Vigil.Messaging;

public sealed class MessagingOptions
{
    public required string ServiceName { get; init; }
    public required string BootstrapServers { get; init; }

    /// <summary>Create topics at startup. On for local runs; in Kubernetes, Strimzi KafkaTopic resources own them.</summary>
    public bool EnsureTopics { get; init; }

    /// <summary>Consumers per process for each registration (<c>Kafka:ConsumersPerInstance</c>, 1-12).</summary>
    public int ConsumersPerInstance { get; init; } = 1;
}

public static class MessagingRegistration
{
    /// <summary>Kafka producer, telemetry and options. Reads <c>ConnectionStrings:kafka</c> and <c>Kafka:EnsureTopics</c>.</summary>
    public static IServiceCollection AddVigilMessaging(this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        var options = new MessagingOptions
        {
            ServiceName = serviceName,
            BootstrapServers = configuration.GetConnectionString("kafka")
                ?? throw new InvalidOperationException("ConnectionStrings:kafka is not set"),
            EnsureTopics = configuration.GetValue("Kafka:EnsureTopics", false),
            ConsumersPerInstance = Math.Clamp(configuration.GetValue("Kafka:ConsumersPerInstance", 1), 1, 12),
        };
        services.AddSingleton(options);
        services.AddSingleton<MessagingTelemetry>();
        services.TryAddTimeProvider();
        services.AddSingleton(_ => new ProducerBuilder<string, byte[]>(new ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = serviceName,
            Acks = Acks.All,
            EnableIdempotence = true,
            LingerMs = 5,
            CompressionType = CompressionType.Lz4,
        }).Build());
        services.AddSingleton<MessagePublisher>();
        if (options.EnsureTopics)
        {
            services.AddHostedService<TopicInitializer>();
        }
        return services;
    }

    /// <summary>Outbox writer and relay. Requires an <c>NpgsqlDataSource</c> in the container.</summary>
    public static IServiceCollection AddOutbox(this IServiceCollection services)
    {
        services.AddHostedService<OutboxRelay>();
        return services;
    }

    public static IServiceCollection AddKafkaConsumer<THandler>(this IServiceCollection services, string groupId, params string[] topics)
        where THandler : class, IMessageHandler
    {
        services.AddScoped<THandler>();
        var registration = new ConsumerRegistration(groupId, topics, typeof(THandler));
        // Each consumer handles its partitions one message at a time (that is what keeps per-account order).
        // Several consumers per process spread the partitions over more threads; order still holds, because a
        // partition belongs to exactly one consumer of the group. Measured on the lab: one consumer per pod
        // left the saga queueing at 100 payments/s.
        var options = (MessagingOptions?)services.LastOrDefault(d => d.ServiceType == typeof(MessagingOptions))?.ImplementationInstance
            ?? throw new InvalidOperationException("Call AddVigilMessaging before AddKafkaConsumer");
        for (int i = 0; i < options.ConsumersPerInstance; i++)
        {
            services.AddSingleton<IHostedService>(sp => ActivatorUtilities.CreateInstance<KafkaConsumerService>(sp, registration));
        }
        services.AddSingleton(registration);
        return services;
    }

    private static void TryAddTimeProvider(this IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }
}

/// <summary>
/// Publishes directly to Kafka, for services without a database (risk). Callers pass a deterministic message id
/// so a re-publish after a crash is recognised as a duplicate by consumers' inboxes.
/// </summary>
public sealed class MessagePublisher(IProducer<string, byte[]> producer, MessagingOptions options)
{
    public Task PublishAsync(string topic, string key, IMessage message, Guid messageId, string correlationId, CancellationToken ct) =>
        producer.ProduceAsync(topic, new Message<string, byte[]>
        {
            Key = key,
            Value = message.ToByteArray(),
            Headers = new Envelope(messageId, MessageTypes.TypeName(message), options.ServiceName, DateTimeOffset.UtcNow,
                key, correlationId, System.Diagnostics.Activity.Current?.Id).ToHeaders(),
        }, ct);
}

/// <summary>Creates topics and this service's dead-letter topics for local runs (12 partitions, ADR-004).</summary>
internal sealed class TopicInitializer(
    MessagingOptions options,
    IEnumerable<ConsumerRegistration> consumers,
    ILogger<TopicInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using IAdminClient admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = options.BootstrapServers }).Build();
        int brokers = admin.GetMetadata(TimeSpan.FromSeconds(10)).Brokers.Count;
        short replication = (short)Math.Min(3, brokers);
        var names = Topics.All
            .Concat(consumers.SelectMany(c => c.Topics.Select(t => Topics.DeadLetter(t, c.GroupId))))
            .Distinct(StringComparer.Ordinal);
        try
        {
            await admin.CreateTopicsAsync(names.Select(n => new TopicSpecification
            {
                Name = n,
                NumPartitions = 12,
                ReplicationFactor = replication,
            }));
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
        {
            // Already there: fine.
        }
        logger.LogInformation("Topics ensured (replication factor {Replication})", replication);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
