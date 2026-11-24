using System.Diagnostics;
using Dapper;
using Google.Protobuf;
using Npgsql;
using Vigil.Contracts;

namespace Vigil.Messaging;

/// <summary>
/// Writes outgoing messages into the <c>outbox</c> table inside the caller's transaction (ADR-003).
/// Nothing reaches Kafka unless that transaction commits; the <see cref="OutboxRelay"/> publishes it afterwards.
/// </summary>
public static class Outbox
{
    public static async Task EnqueueAsync(
        NpgsqlTransaction transaction,
        string topic,
        string key,
        IMessage message,
        string correlationId,
        Guid? messageId = null,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO outbox (message_id, topic, message_key, message_type, payload, correlation_id, traceparent)
            VALUES (@MessageId, @Topic, @Key, @Type, @Payload, @CorrelationId, @TraceParent)
            """;
        await transaction.Connection!.ExecuteAsync(new CommandDefinition(sql, new
        {
            MessageId = messageId ?? Guid.CreateVersion7(),
            Topic = topic,
            Key = key,
            Type = MessageTypes.TypeName(message),
            Payload = message.ToByteArray(),
            CorrelationId = correlationId,
            TraceParent = Activity.Current?.Id,
        }, transaction, cancellationToken: ct));
    }
}

/// <summary>Records handled messages so a redelivered message has no second effect.</summary>
public static class Inbox
{
    /// <summary>
    /// Returns false when this consumer group already handled the message; the caller must then skip all effects.
    /// Call it first inside the handler's transaction.
    /// </summary>
    public static async Task<bool> TryMarkHandledAsync(NpgsqlTransaction transaction, string consumer, Guid messageId, CancellationToken ct)
    {
        const string sql = "INSERT INTO inbox (consumer, message_id) VALUES (@consumer, @messageId) ON CONFLICT DO NOTHING";
        int rows = await transaction.Connection!.ExecuteAsync(
            new CommandDefinition(sql, new { consumer, messageId }, transaction, cancellationToken: ct));
        return rows == 1;
    }
}
