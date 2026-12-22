using System.Globalization;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Data;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// Pausing a run for a prompt of another session. The main run suspends like a run that waits for a client
/// (state <c>WaitingForClient</c>, so every query for active runs still counts it) and frees the single run queue;
/// its subagents wait in place before their next model round. A pause survives a gateway restart.
/// </summary>
public sealed partial class RunRepository
{
    private const string ActiveRunStates = "('Queued','Running','WaitingForClient')";

    internal async Task<RunPauseState> RequestPauseAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO run_pauses(run_id, requested_at, suspended)
            SELECT run_id, $now, 0 FROM runs WHERE run_id = $run AND state IN {ActiveRunStates}
                AND json_extract(request_json, '$.subagent') IS NULL
            ON CONFLICT(run_id) DO NOTHING;
            SELECT (SELECT state FROM runs WHERE run_id = $run),
                (SELECT suspended FROM run_pauses WHERE run_id = $run);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        string? state;
        long? suspended;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
                throw new KeyNotFoundException("Run not found.");
            state = reader.GetString(0);
            suspended = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        if (suspended is null || state is not ("Queued" or "Running" or "WaitingForClient"))
            return new(runId, "inactive");
        // Wakes the model calls of this run and its subagents: while one still waits for the model or reads its prompt
        // it stops at once, so the other session gets the GPU and the slot of the copy.
        _steeringNotifier.Notify(runId);
        foreach (var child in await GetActiveSubagentIdsAsync(runId, cancellationToken).ConfigureAwait(false))
            _steeringNotifier.Notify(child);
        _notifier.Notify(runId);
        return new(runId, suspended == 1 ? "paused" : "pauseRequested");
    }

    private async Task<IReadOnlyList<string>> GetActiveSubagentIdsAsync(string parentRunId, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT run_id FROM runs WHERE state IN {ActiveRunStates} AND json_extract(request_json, '$.subagent.parentRunId') = $parent;";
        command.Parameters.AddWithValue("$parent", parentRunId);
        List<string> children = [];
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) children.Add(reader.GetString(0));
        return children;
    }

    /// <summary>Whether this run or the run that started it (subagents) is paused.</summary>
    internal async Task<bool> IsPauseRequestedAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE lineage(run_id, depth) AS (
                SELECT $run, 0
                UNION ALL
                SELECT json_extract(r.request_json, '$.subagent.parentRunId'), lineage.depth + 1
                FROM runs r JOIN lineage ON r.run_id = lineage.run_id
                WHERE json_extract(r.request_json, '$.subagent.parentRunId') IS NOT NULL AND lineage.depth < 8)
            SELECT EXISTS(SELECT 1 FROM run_pauses p JOIN lineage ON p.run_id = lineage.run_id);
            """;
        command.Parameters.AddWithValue("$run", runId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Suspends a paused main run at its round boundary; false when it was resumed or ended meanwhile.</summary>
    internal async Task<bool> TrySuspendForPauseAsync(string runId, CancellationToken cancellationToken = default)
    {
        bool suspended;
        await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                UPDATE runs SET state = 'WaitingForClient', updated_at = $now
                WHERE run_id = $run AND state IN {ActiveRunStates}
                    AND EXISTS (SELECT 1 FROM run_pauses WHERE run_id = $run);
                """;
            command.Parameters.AddWithValue("$run", runId);
            command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            suspended = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            if (suspended)
            {
                command.CommandText = "UPDATE run_pauses SET suspended = 1 WHERE run_id = $run;";
                _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (suspended) await AppendEventAsync(runId, RunEventTypes.RunPaused, new { }, cancellationToken).ConfigureAwait(false);
        return suspended;
    }

    /// <summary>Ends the pause. Returns whether the run left the queue and must be queued again.</summary>
    internal async Task<(RunPauseState State, bool Enqueue)> ResumeAsync(string runId, CancellationToken cancellationToken = default)
    {
        long? suspended;
        bool requeued = false;
        await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$run", runId);
            command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            command.CommandText = "DELETE FROM run_pauses WHERE run_id = $run RETURNING suspended;";
            suspended = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is { } value and not DBNull
                ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : null;
            if (suspended == 1)
            {
                command.CommandText = "UPDATE runs SET state = 'Queued', updated_at = $now WHERE run_id = $run AND state = 'WaitingForClient';";
                requeued = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (suspended is null) return (new(runId, "inactive"), false);
        if (requeued) await AppendEventAsync(runId, RunEventTypes.RunResumed, new { }, cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
        return (new(runId, "resumed"), requeued);
    }

    /// <summary>Subagents of a paused run wait here before their next model round (they are not in the run queue).</summary>
    internal async Task WaitWhilePausedAsync(string runId, CancellationToken cancellationToken)
    {
        while (await IsPauseRequestedAsync(runId, cancellationToken).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
    }
}
