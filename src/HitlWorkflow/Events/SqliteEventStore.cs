using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace HitlWorkflow.Events;

public sealed class ConcurrencyException(string runId, long expected, long actual)
    : Exception($"A execução '{runId}' mudou por outro processo (versão esperada {expected}, atual {actual}). Rode 'status' e tente de novo.");

/// <summary>
/// Append-only event log in SQLite. Each run has a gapless version sequence; the unique index
/// on (run_id, version) rejects two writers that read the same state.
/// </summary>
public sealed class SqliteEventStore
{
    private readonly string _connectionString;
    private readonly TimeProvider _time;

    public SqliteEventStore(string databasePath, TimeProvider? time = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // No pooling: every call opens and closes the file, so a new process (or test) sees a clean state.
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        _time = time ?? TimeProvider.System;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS events (
                run_id     TEXT    NOT NULL,
                version    INTEGER NOT NULL,
                type       TEXT    NOT NULL,
                step_id    TEXT    NULL,
                data       TEXT    NOT NULL,
                created_at TEXT    NOT NULL,
                PRIMARY KEY (run_id, version)
            );
            """;
        command.ExecuteNonQuery();
    }

    public async Task<IReadOnlyList<StoredEvent>> LoadAsync(string runId, CancellationToken ct = default)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version, type, step_id, data, created_at FROM events WHERE run_id = $run ORDER BY version";
        command.Parameters.AddWithValue("$run", runId);

        var events = new List<StoredEvent>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            events.Add(new StoredEvent(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                JsonNode.Parse(reader.GetString(3))!.AsObject(),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
        }

        return events;
    }

    /// <summary>Appends events after <paramref name="expectedVersion"/> in one transaction; returns the new version.</summary>
    public async Task<long> AppendAsync(string runId, long expectedVersion, IReadOnlyList<NewEvent> events, CancellationToken ct = default)
    {
        await using var connection = Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT COALESCE(MAX(version), 0) FROM events WHERE run_id = $run";
            check.Parameters.AddWithValue("$run", runId);
            var actual = (long)(await check.ExecuteScalarAsync(ct))!;
            if (actual != expectedVersion)
            {
                throw new ConcurrencyException(runId, expectedVersion, actual);
            }
        }

        var version = expectedVersion;
        var now = _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        foreach (var e in events)
        {
            version++;
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO events (run_id, version, type, step_id, data, created_at)
                VALUES ($run, $version, $type, $step, $data, $at)
                """;
            insert.Parameters.AddWithValue("$run", runId);
            insert.Parameters.AddWithValue("$version", version);
            insert.Parameters.AddWithValue("$type", e.Type);
            insert.Parameters.AddWithValue("$step", (object?)e.StepId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$data", e.Data.ToJsonString());
            insert.Parameters.AddWithValue("$at", now);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return version;
    }

    public async Task<IReadOnlyList<string>> ListRunIdsAsync(CancellationToken ct = default)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT run_id FROM events WHERE version = 1 ORDER BY created_at, run_id";

        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
