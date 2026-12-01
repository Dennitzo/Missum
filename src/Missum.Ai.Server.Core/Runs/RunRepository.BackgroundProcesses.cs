using System.Globalization;
using Missum.Ai.Server.Core.Data;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunRepository
{
    /// <summary>A Queued run older than this without progress is assumed to have lost its queue entry.</summary>
    internal static readonly TimeSpan StalledQueuedRunAge = TimeSpan.FromSeconds(60);

    // Starts with a separator so it can follow FROM or a comma in a composed statement.
    private const string DeliverableBackgroundResultPredicate = """

        json_each(checkpoint.checkpoint_json, '$.backgroundProcesses') process
            JOIN client_tool_results result ON result.proposal_id = json_extract(process.value, '$.proposalId')
        WHERE result.run_id = checkpoint.run_id
            AND COALESCE(json_extract(process.value, '$.delivered'), 0) = 0
        """;

    /// <summary>True when a detached process of this run has a result that was not yet given to the model.</summary>
    internal async Task<bool> HasDeliverableBackgroundResultAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM run_checkpoints checkpoint,
            """ + DeliverableBackgroundResultPredicate + """
                AND checkpoint.run_id = $run);
            """;
        command.Parameters.AddWithValue("$run", runId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>
    /// Atomically suspends a run at its background completion barrier. The persisted checkpoint
    /// already marks the barrier, so a result committed after this transaction requeues the run
    /// and a result committed before it prevents the suspension.
    /// </summary>
    internal async Task<bool> TrySuspendForBackgroundAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE runs SET state = 'WaitingForClient', updated_at = $now
            WHERE run_id = $run AND state IN ('Queued', 'Running', 'WaitingForClient')
              AND EXISTS (SELECT 1 FROM run_checkpoints checkpoint WHERE checkpoint.run_id = $run
                  AND json_extract(checkpoint.checkpoint_json, '$.waitingForBackground') = 1)
              AND NOT EXISTS (SELECT 1 FROM run_steering_inputs WHERE run_id = $run AND applied_at IS NULL)
              AND NOT EXISTS (SELECT 1 FROM run_checkpoints checkpoint,
            """ + DeliverableBackgroundResultPredicate + """
                  AND checkpoint.run_id = $run);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var suspended = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (suspended) _notifier.Notify(runId);
        return suspended;
    }

    /// <summary>
    /// Gateway-side wake-ups that never depend on a client heartbeat: a pending process reached
    /// its background grace period, a suspended background barrier has a result, or a run lost its
    /// queue entry although its pending result already exists. Each run is claimed once per sweep;
    /// a Queued run only after <see cref="StalledQueuedRunAge"/> without a state change.
    /// </summary>
    internal async Task<IReadOnlyList<string>> QueueDueBackgroundWorkAsync(DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE runs SET state = 'Queued', updated_at = $now, error_code = NULL
            WHERE run_id IN (
                SELECT run.run_id FROM runs run
                JOIN run_checkpoints checkpoint ON checkpoint.run_id = run.run_id
                WHERE (run.state = 'WaitingForClient' OR run.state = 'Queued' AND julianday(run.updated_at) <= julianday($stale))
                  AND (
                    EXISTS (SELECT 1 FROM client_tool_results result WHERE result.run_id = run.run_id
                        AND result.proposal_id = json_extract(checkpoint.checkpoint_json, '$.pendingProposalId'))
                    OR run.state = 'WaitingForClient'
                        AND julianday(json_extract(checkpoint.checkpoint_json, '$.pendingDetachAt')) <= julianday($now)
                    OR json_extract(checkpoint.checkpoint_json, '$.waitingForBackground') = 1
                        AND EXISTS (SELECT 1 FROM
            """ + DeliverableBackgroundResultPredicate + """
                        )
                  )
                ORDER BY run.created_at
                LIMIT 64
            )
            RETURNING run_id;
            """;
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(now));
        command.Parameters.AddWithValue("$stale", MissumAiDatabase.FormatTimestamp(now - StalledQueuedRunAge));
        var runIds = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) runIds.Add(reader.GetString(0));
        foreach (var runId in runIds) _notifier.Notify(runId);
        return runIds;
    }
}
