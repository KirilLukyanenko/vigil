using System.Reflection;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Vigil.Messaging;

/// <summary>
/// Applies embedded <c>Sql/*.sql</c> files in name order, once each, under a Postgres advisory lock so that
/// several replicas starting together do not race (ADR-008).
/// </summary>
public static class Migrator
{
    private const long LockKey = 0x5649_4749_4C5F_4D49; // "VIGIL_MI"

    public static async Task RunAsync(NpgsqlDataSource dataSource, IEnumerable<Assembly> assemblies, ILogger logger, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_lock(@LockKey)", new { LockKey }, cancellationToken: ct));
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "CREATE TABLE IF NOT EXISTS schema_migrations (id text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())",
                cancellationToken: ct));
            var applied = (await connection.QueryAsync<string>(new CommandDefinition("SELECT id FROM schema_migrations", cancellationToken: ct)))
                .ToHashSet(StringComparer.Ordinal);

            foreach (Assembly assembly in assemblies)
            {
                string prefix = assembly.GetName().Name + ".Sql.";
                foreach (string resource in assembly.GetManifestResourceNames()
                             .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
                             .Order(StringComparer.Ordinal))
                {
                    string id = assembly.GetName().Name + "/" + resource[prefix.Length..];
                    if (applied.Contains(id))
                    {
                        continue;
                    }
                    await using Stream stream = assembly.GetManifestResourceStream(resource)!;
                    using var reader = new StreamReader(stream);
                    string sql = await reader.ReadToEndAsync(ct);

                    await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct);
                    await connection.ExecuteAsync(new CommandDefinition(sql, transaction: tx, cancellationToken: ct));
                    await connection.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO schema_migrations (id) VALUES (@id)", new { id }, tx, cancellationToken: ct));
                    await tx.CommitAsync(ct);
                    logger.LogInformation("Applied migration {Migration}", id);
                }
            }
        }
        finally
        {
            await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_unlock(@LockKey)", new { LockKey }, cancellationToken: CancellationToken.None));
        }
    }
}
