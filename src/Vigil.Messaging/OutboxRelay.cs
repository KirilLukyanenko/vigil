using Confluent.Kafka;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Vigil.Messaging;

/// <summary>
/// Publishes committed outbox rows to Kafka in id order and marks them sent (ADR-003).
/// One replica at a time holds a session advisory lock and publishes; the others wait to take over.
/// LISTEN/NOTIFY wakes the relay right after a commit, with a one-second poll as a fallback.
/// </summary>
public sealed class OutboxRelay(
    NpgsqlDataSource dataSource,
    IProducer<string, byte[]> producer,
    MessagingOptions options,
    MessagingTelemetry telemetry,
    TimeProvider time,
    ILogger<OutboxRelay> logger) : BackgroundService
{
    private const long LockKey = 0x5649_4749_4C5F_4F42; // "VIGIL_OB"
    private const int BatchSize = 500;
    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CleanupEvery = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using NpgsqlConnection lockConnection = await dataSource.OpenConnectionAsync(stoppingToken);
                bool isLeader = await lockConnection.ExecuteScalarAsync<bool>(
                    new CommandDefinition("SELECT pg_try_advisory_lock(@LockKey)", new { LockKey }, cancellationToken: stoppingToken));
                if (!isLeader)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                logger.LogInformation("Outbox relay is active on this replica");
                await lockConnection.ExecuteAsync(new CommandDefinition("LISTEN outbox", cancellationToken: stoppingToken));
                DateTimeOffset nextCleanup = time.GetUtcNow();

                while (!stoppingToken.IsCancellationRequested)
                {
                    int published = await PublishBatchAsync(stoppingToken);
                    if (time.GetUtcNow() >= nextCleanup)
                    {
                        await CleanupAsync(stoppingToken);
                        nextCleanup = time.GetUtcNow() + CleanupEvery;
                    }
                    if (published < BatchSize)
                    {
                        // Returns early when a NOTIFY arrives; the lock connection also proves we still hold the lock.
                        await lockConnection.WaitAsync(IdlePoll, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox relay failed; retrying");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private async Task<int> PublishBatchAsync(CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        var rows = (await connection.QueryAsync<OutboxRow>(new CommandDefinition(
            """
            SELECT id, message_id AS MessageId, topic, message_key AS MessageKey, message_type AS MessageType,
                   payload, correlation_id AS CorrelationId, traceparent AS TraceParent, created_at AS CreatedAtUtc
            FROM outbox WHERE sent_at IS NULL ORDER BY id LIMIT @BatchSize
            """, new { BatchSize }, cancellationToken: ct))).ToList();
        if (rows.Count == 0)
        {
            return 0;
        }

        // Pipeline the whole batch; the idempotent producer keeps per-partition order.
        var deliveries = rows.Select(r => producer.ProduceAsync(r.Topic, new Message<string, byte[]>
        {
            Key = r.MessageKey,
            Value = r.Payload,
            Headers = new Envelope(r.MessageId, r.MessageType, options.ServiceName, r.CreatedAt, r.MessageKey,
                r.CorrelationId, r.TraceParent).ToHeaders(),
        }, ct)).ToList();

        // Mark only the prefix that was delivered: a failed row and everything after it is retried, so a later
        // message is never marked sent before an earlier one. Retried duplicates are dropped by consumers' inboxes.
        var sent = new List<long>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            try
            {
                await deliveries[i];
                sent.Add(rows[i].Id);
            }
            catch (ProduceException<string, byte[]> ex)
            {
                logger.LogWarning(ex, "Publishing outbox message {MessageId} failed; will retry", rows[i].MessageId);
                break;
            }
        }

        if (sent.Count > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE outbox SET sent_at = now() WHERE id = ANY(@sent)", new { sent }, cancellationToken: ct));
            telemetry.OutboxPublished.Add(sent.Count);
            DateTimeOffset now = time.GetUtcNow();
            foreach (OutboxRow row in rows.Take(sent.Count))
            {
                telemetry.OutboxLag.Record((now - row.CreatedAt).TotalSeconds);
            }
        }
        return sent.Count;
    }

    private async Task CleanupAsync(CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM outbox WHERE sent_at < now() - interval '1 day';
            DELETE FROM inbox WHERE handled_at < now() - interval '7 days';
            """, cancellationToken: ct));
    }

    // A class with setters, not a positional record: Dapper matches constructors by exact column types, and
    // Npgsql returns timestamptz as DateTime.
    private sealed class OutboxRow
    {
        public long Id { get; set; }
        public Guid MessageId { get; set; }
        public string Topic { get; set; } = "";
        public string MessageKey { get; set; } = "";
        public string MessageType { get; set; } = "";
        public byte[] Payload { get; set; } = [];
        public string CorrelationId { get; set; } = "";
        public string? TraceParent { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTimeOffset CreatedAt => new(DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc));
    }
}
