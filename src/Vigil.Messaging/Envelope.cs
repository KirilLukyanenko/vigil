using System.Text;
using Confluent.Kafka;
using Google.Protobuf;

namespace Vigil.Messaging;

/// <summary>
/// Message metadata carried in Kafka headers, CloudEvents style (ADR-007). The value is the bare Protobuf payload.
/// </summary>
public sealed record Envelope(
    Guid MessageId,
    string Type,
    string Source,
    DateTimeOffset Time,
    string Key,
    string CorrelationId,
    string? TraceParent)
{
    public const string IdHeader = "ce_id";
    public const string TypeHeader = "ce_type";
    public const string SourceHeader = "ce_source";
    public const string TimeHeader = "ce_time";
    public const string CorrelationHeader = "correlation_id";
    public const string TraceParentHeader = "traceparent";

    public Headers ToHeaders()
    {
        var headers = new Headers
        {
            { IdHeader, Encoding.UTF8.GetBytes(MessageId.ToString()) },
            { TypeHeader, Encoding.UTF8.GetBytes(Type) },
            { SourceHeader, Encoding.UTF8.GetBytes(Source) },
            { TimeHeader, Encoding.UTF8.GetBytes(Time.ToString("O")) },
            { CorrelationHeader, Encoding.UTF8.GetBytes(CorrelationId) },
        };
        if (TraceParent is not null)
        {
            headers.Add(TraceParentHeader, Encoding.UTF8.GetBytes(TraceParent));
        }
        return headers;
    }

    /// <summary>Reads the envelope from headers; null when a required header is missing or malformed.</summary>
    public static Envelope? FromHeaders(string key, Headers headers)
    {
        string? id = Get(headers, IdHeader);
        string? type = Get(headers, TypeHeader);
        if (id is null || type is null || !Guid.TryParse(id, out Guid messageId))
        {
            return null;
        }
        DateTimeOffset time = DateTimeOffset.TryParse(Get(headers, TimeHeader), out DateTimeOffset t) ? t : DateTimeOffset.UtcNow;
        return new Envelope(messageId, type, Get(headers, SourceHeader) ?? "unknown", time, key,
            Get(headers, CorrelationHeader) ?? id, Get(headers, TraceParentHeader));
    }

    private static string? Get(Headers headers, string name) =>
        headers.TryGetLastBytes(name, out byte[] value) ? Encoding.UTF8.GetString(value) : null;
}

/// <summary>A message read from Kafka: envelope plus the parsed Protobuf payload.</summary>
public sealed record IncomingMessage(Envelope Envelope, IMessage Payload, string Topic, int Partition, long Offset);
