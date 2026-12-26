using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Data;
using Missum.Ai.Server.Core.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunRepository
{
    private readonly MissumAiDatabase _database;
    private readonly RunEventNotifier _notifier;
    private readonly JsonSerializerOptions _checkpointJsonOptions;

    public RunRepository(MissumAiDatabase database, RunEventNotifier notifier)
    {
        _database = database;
        _notifier = notifier;
        _checkpointJsonOptions = new JsonSerializerOptions(database.JsonOptions)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };
    }

    public Task<(RunSnapshot Snapshot, bool Created)> CreateAsync(
        RunRequest request, string? idempotencyKey, CancellationToken cancellationToken = default) =>
        CreateOrRestoreByKeyAsync(request, idempotencyKey, cancellationToken);

    public async Task<RunRequest?> GetRequestAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT request_json FROM runs WHERE run_id = $id;";
        command.Parameters.AddWithValue("$id", runId);
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        var request = json is null ? null : DeserializeRequest(json, _database.JsonOptions);
        if (request is null) return null;
        // The original POST remains the immutable idempotency binding. Applied
        // steering grants are a durable runtime projection, not a request rewrite.
        command.CommandText = "SELECT DISTINCT j.value FROM run_events e, json_each(e.data_json,'$.uploadIds') j WHERE e.run_id=$id AND e.event_type='run.steering.applied' AND j.type='text';";
        var uploads = (request.UploadIds ?? []).ToHashSet(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) uploads.Add(reader.GetString(0));
        return uploads.Count == (request.UploadIds?.Count ?? 0) ? request : request with { UploadIds = uploads.ToArray() };
    }

    public async Task<RunSnapshot?> GetAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.run_id, r.state, r.mode, r.selected_model, r.session_title,
                   COALESCE(MAX(e.id), 0), r.created_at, r.updated_at, r.error_code
            FROM runs r
            LEFT JOIN run_events e ON e.run_id = r.run_id
            WHERE r.run_id = $id
            GROUP BY r.run_id;
            """;
        command.Parameters.AddWithValue("$id", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSnapshot(reader)
            : null;
    }

    public async Task<IReadOnlyList<RunEvent>> GetEventsAfterAsync(
        string runId,
        long lastEventId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, event_type, data_json, created_at
            FROM run_events
            WHERE run_id = $run AND id > $after
            ORDER BY id ASC;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$after", lastEventId);
        var events = new List<RunEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            using var document = JsonDocument.Parse(reader.GetString(2));
            events.Add(new RunEvent(
                reader.GetInt64(0),
                runId,
                reader.GetString(1),
                MissumAiDatabase.ParseTimestamp(reader.GetString(3)),
                document.RootElement.Clone()));
        }

        return events;
    }

    // The database lives on a bind mount of the host; a write can wait longer than the busy timeout while the disk
    // is slow. Such an event is written again a few times before the caller sees the error.
    private const int LockAttempts = 4;

    /// <summary>SQLITE_BUSY or SQLITE_LOCKED: another writer held the database; nothing was written.</summary>
    internal static bool IsTransientLock(Exception exception) =>
        exception is SqliteException { SqliteErrorCode: 5 or 6 };

    public async Task<RunEvent> AppendEventAsync<T>(
        string runId,
        string eventType,
        T data,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await AppendEventOnceAsync(runId, eventType, data, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (IsTransientLock(exception) && attempt < LockAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// For events that only report progress (token counts, waiting, reasoning text): a database that stays locked
    /// skips the event instead of ending the model's answer. Returns null when it was skipped.
    /// </summary>
    public async Task<RunEvent?> TryAppendProgressEventAsync<T>(
        string runId,
        string eventType,
        T data,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await AppendEventAsync(runId, eventType, data, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (IsTransientLock(exception))
        {
            return null;
        }
    }

    private async Task<RunEvent> AppendEventOnceAsync<T>(
        string runId,
        string eventType,
        T data,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(data, _database.JsonOptions);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
            VALUES($run, $type, $data, $created);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$type", eventType);
        command.Parameters.AddWithValue("$data", json);
        command.Parameters.AddWithValue("$created", MissumAiDatabase.FormatTimestamp(now));
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        using var document = JsonDocument.Parse(json);
        var result = new RunEvent(id, runId, eventType, now, document.RootElement.Clone());
        _notifier.Notify(runId);
        return result;
    }

    internal async Task<bool> FinalizeConversationAsync(
        string runId, RunCompletedEvent completed, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE runs SET state = 'Completed', selected_model = COALESCE($model, selected_model),
                session_title = COALESCE($title, session_title), error_code = NULL, updated_at = $now
            WHERE run_id = $run AND state IN ('Queued', 'Running', 'WaitingForClient')
                AND NOT EXISTS (SELECT 1 FROM run_steering_inputs WHERE run_id = $run AND applied_at IS NULL);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$model", (object?)completed.ModelId ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", (object?)completed.SessionTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        // A committed cancel/failure or an earlier completion is authoritative.
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1) return false;
        command.CommandText = """
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
                VALUES($run, $type, $data, $now);
            -- The session context is copied once here (and on DeleteCheckpointAsync), not on every
            -- round's checkpoint save: unfinished runs are continued from their live checkpoint.
            INSERT INTO coding_session_contexts(run_id, checkpoint_json)
            SELECT c.run_id, c.checkpoint_json FROM run_checkpoints c JOIN runs r ON r.run_id = c.run_id
            WHERE c.run_id = $run AND (
                (r.mode = 'Coding' AND json_extract(r.request_json, '$.codingOptions.workspacePath') IS NOT NULL)
                OR (r.mode IN ('Auto','General') AND json_extract(r.request_json, '$.sessionId') IS NOT NULL))
            ON CONFLICT(run_id) DO UPDATE SET checkpoint_json = excluded.checkpoint_json;
            DELETE FROM run_checkpoints WHERE run_id = $run;
            """;
        command.Parameters.AddWithValue("$type", RunEventTypes.RunCompleted);
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(completed, _database.JsonOptions));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        // None of state, completion receipt and checkpoint deletion is visible
        // on its own. Recovery can never restart a completed run without its checkpoint.
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
        return true;
    }

    internal async Task<RunEvent?> EnsureClientToolProposedEventAsync(
        string runId, string proposalId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$type", RunEventTypes.ClientToolProposed);
        command.CommandText = """
            SELECT id, data_json, created_at FROM run_events
            WHERE run_id = $run AND event_type = $type AND json_extract(data_json, '$.proposalId') = $proposal
            ORDER BY id LIMIT 1;
            """;
        RunEvent? published = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                published = new RunEvent(reader.GetInt64(0), runId, RunEventTypes.ClientToolProposed,
                    MissumAiDatabase.ParseTimestamp(reader.GetString(2)), JsonSerializer.Deserialize<JsonElement>(reader.GetString(1)));
        }
        if (published is null)
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM run_steering_inputs WHERE run_id = $run AND applied_at IS NULL);";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
                return null;
        }
        command.CommandText = """
            SELECT proposal.proposal_json FROM client_tool_proposals proposal
            JOIN runs run ON run.run_id = proposal.run_id
            JOIN run_checkpoints checkpoint ON checkpoint.run_id = run.run_id
            WHERE proposal.run_id = $run AND proposal.proposal_id = $proposal
              AND json_extract(checkpoint.checkpoint_json, '$.pendingProposalId') = $proposal
              AND run.state IN ('Queued', 'Running', 'WaitingForClient')
              AND NOT EXISTS(SELECT 1 FROM client_tool_results result WHERE result.proposal_id = $proposal);
            """;
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string proposalJson)
            return published;
        var now = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(now));
        command.CommandText = "UPDATE runs SET state = 'WaitingForClient', updated_at = $now WHERE run_id = $run;";
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (published is null)
        {
            command.CommandText = """
                INSERT INTO run_events(run_id, event_type, data_json, created_at)
                    VALUES($run, $type, $data, $now);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$data", proposalJson);
            var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            var proposal = JsonSerializer.Deserialize<ToolProposal>(proposalJson, _database.JsonOptions)
                ?? throw new InvalidDataException("The persisted client tool proposal is invalid.");
            published = new RunEvent(id, runId, RunEventTypes.ClientToolProposed, now, JsonSerializer.Deserialize<JsonElement>(proposalJson));
            command.CommandText = "INSERT INTO run_events(run_id, event_type, data_json, created_at) VALUES($run, $waiting, $waitingData, $now);";
            command.Parameters.AddWithValue("$waiting", RunEventTypes.RunWaitingForClient);
            command.Parameters.AddWithValue("$waitingData", JsonSerializer.Serialize(new
            {
                proposalId, tool = proposal.Name, expiresAt = proposal.ExpiresAt,
            }, _database.JsonOptions));
            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
        return published;
    }

    public async Task UpdateStateAsync(
        string runId,
        RunState state,
        string? selectedModel = null,
        string? sessionTitle = null,
        string? errorCode = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE runs
            SET state = $state,
                selected_model = COALESCE($model, selected_model),
                session_title = COALESCE($title, session_title),
                error_code = $error,
                updated_at = $updated
            WHERE run_id = $id AND (state != 'Cancelled' OR $state = 'Cancelled');
            """;
        command.Parameters.AddWithValue("$state", state.ToString());
        command.Parameters.AddWithValue("$model", (object?)selectedModel ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", (object?)sessionTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)errorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", runId);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
    }

    public async Task<IReadOnlyList<string>> RecoverAsync(CancellationToken cancellationToken = default)
    {
        // Expired-history cleanup also starts as a background service. Waiting
        // asynchronously here lets that transaction finish instead of timing
        // out BEGIN and restarting the host before cleanup can ever commit.
        using var maintenance = await _database.EnterMaintenanceAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var retireFollowUps = connection.CreateCommand())
        {
            retireFollowUps.Transaction = (SqliteTransaction)transaction;
            // Obsolete automatic follow-ups must not run after upgrade. The
            // accepted events remain in the journal for historical display.
            retireFollowUps.CommandText = """
                DELETE FROM run_steering_inputs AS input
                WHERE input.applied_at IS NULL AND EXISTS (
                    SELECT 1 FROM run_events accepted
                    WHERE accepted.run_id = input.run_id AND accepted.event_type = 'run.steering.accepted'
                    AND json_extract(accepted.data_json, '$.inputId') = input.input_id
                    AND json_extract(accepted.data_json, '$.agentProfile') = 'loop');
                """;
            _ = await retireFollowUps.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await using (var interrupt = connection.CreateCommand())
        {
            interrupt.Transaction = (SqliteTransaction)transaction;
            interrupt.CommandText = """
                UPDATE runs SET state = $interrupted, error_code = 'run.gateway_restarted', updated_at = $now
                WHERE state = $running AND mode != 'Coding'
                    AND COALESCE(json_extract(request_json, '$.deepResearch'), 0) != 1
                    AND NOT (COALESCE(json_extract(request_json, '$.researchOptions.protocolVersion'), 0) >= 2
                        AND EXISTS (SELECT 1 FROM json_each(json_extract(request_json, '$.clientCapabilities'))
                            WHERE value = 'research.deliverables' COLLATE NOCASE))
                    AND NOT EXISTS (SELECT 1 FROM run_steering_inputs s WHERE s.run_id = runs.run_id);
                """;
            interrupt.Parameters.AddWithValue("$interrupted", RunState.Interrupted.ToString());
            interrupt.Parameters.AddWithValue("$running", RunState.Running.ToString());
            interrupt.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            _ = await interrupt.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var resumeCoding = connection.CreateCommand())
        {
            resumeCoding.Transaction = (SqliteTransaction)transaction;
            resumeCoding.CommandText = """
                UPDATE runs SET state = $queued, error_code = NULL, updated_at = $now
                WHERE (mode = 'Coding'
                    OR (mode IN ('General', 'Auto') AND json_extract(request_json, '$.deepResearch') = 1)
                    OR (COALESCE(json_extract(request_json, '$.researchOptions.protocolVersion'), 0) >= 2
                        AND EXISTS (SELECT 1 FROM json_each(json_extract(request_json, '$.clientCapabilities'))
                            WHERE value = 'research.deliverables' COLLATE NOCASE))
                    OR json_extract(request_json, '$.subagent.parentRunId') IS NOT NULL
                    OR EXISTS (SELECT 1 FROM runs child WHERE json_extract(child.request_json, '$.subagent.parentRunId') = runs.run_id
                        AND child.state IN ('Queued', 'Running', 'WaitingForClient', 'Interrupted'))
                    OR EXISTS (SELECT 1 FROM run_steering_inputs s WHERE s.run_id = runs.run_id)) AND (
                    state = $running OR (state = $interrupted AND error_code IN ('run.gateway_stopped', 'run.gateway_restarted'))
                );
                """;
            resumeCoding.Parameters.AddWithValue("$queued", RunState.Queued.ToString());
            resumeCoding.Parameters.AddWithValue("$running", RunState.Running.ToString());
            resumeCoding.Parameters.AddWithValue("$interrupted", RunState.Interrupted.ToString());
            resumeCoding.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            _ = await resumeCoding.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var refreshScientificState = connection.CreateCommand())
        {
            refreshScientificState.Transaction = (SqliteTransaction)transaction;
            refreshScientificState.CommandText = """
                UPDATE run_checkpoints SET checkpoint_json = json_set(checkpoint_json, '$.canonicalStateReadRequired', json('true'))
                WHERE run_id IN (SELECT run_id FROM runs
                    WHERE state IN ('Queued', 'WaitingForClient')
                      AND COALESCE(json_extract(request_json, '$.researchOptions.protocolVersion'), 0) >= 2
                      AND EXISTS (SELECT 1 FROM json_each(json_extract(request_json, '$.clientCapabilities'))
                          WHERE value = 'research.deliverables' COLLATE NOCASE));
                """;
            _ = await refreshScientificState.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await ExtendLegacyClientProposalLifetimeAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);

        await using (var retireRemovedModes = connection.CreateCommand())
        {
            retireRemovedModes.Transaction = (SqliteTransaction)transaction;
            retireRemovedModes.CommandText = """
                UPDATE runs
                SET state = $failed, error_code = 'run.mode_removed', updated_at = $now
                WHERE mode = 'Code' AND state IN ($queued, $running, $waiting, $interrupted);
                """;
            retireRemovedModes.Parameters.AddWithValue("$failed", RunState.Failed.ToString());
            retireRemovedModes.Parameters.AddWithValue("$queued", RunState.Queued.ToString());
            retireRemovedModes.Parameters.AddWithValue("$running", RunState.Running.ToString());
            retireRemovedModes.Parameters.AddWithValue("$waiting", RunState.WaitingForClient.ToString());
            retireRemovedModes.Parameters.AddWithValue("$interrupted", RunState.Interrupted.ToString());
            retireRemovedModes.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            _ = await retireRemovedModes.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var queued = new List<string>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = (SqliteTransaction)transaction;
            select.CommandText = "SELECT run_id FROM runs WHERE state IN ($state, $waiting) ORDER BY created_at;";
            select.Parameters.AddWithValue("$state", RunState.Queued.ToString());
            select.Parameters.AddWithValue("$waiting", RunState.WaitingForClient.ToString());
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                queued.Add(reader.GetString(0));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return queued;
    }

    public async Task<bool> SaveClientToolResultAsync(
        string runId,
        ClientToolResult result,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var receipt = connection.CreateCommand())
        {
            // The commit may have succeeded while its HTTP acknowledgement was
            // lost. Accept the existing receipt even after handoff expiry without
            // rewriting its result or changing the run's state.
            receipt.CommandText = "SELECT run_id FROM client_tool_results WHERE proposal_id = $proposal;";
            receipt.Parameters.AddWithValue("$proposal", result.ProposalId);
            if (await receipt.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string owner)
            {
                if (string.Equals(owner, runId, StringComparison.Ordinal)) return false;
                throw new InvalidOperationException("Client tool result belongs to another run.");
            }
        }
        await ExtendLegacyClientProposalLifetimeAsync(connection, null, cancellationToken).ConfigureAwait(false);
        await using (var validate = connection.CreateCommand())
        {
            validate.CommandText = """
                SELECT COUNT(*) FROM client_tool_proposals
                WHERE proposal_id = $proposal AND run_id = $run AND expires_at > $now;
                """;
            validate.Parameters.AddWithValue("$proposal", result.ProposalId);
            validate.Parameters.AddWithValue("$run", runId);
            validate.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            var valid = Convert.ToInt64(await validate.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (valid != 1)
            {
                throw new InvalidOperationException("Client tool proposal is unknown, expired, or belongs to another run.");
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO client_tool_results(proposal_id, run_id, result_json, created_at)
            VALUES($proposal, $run, $result, $created)
            ON CONFLICT(proposal_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$proposal", result.ProposalId);
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(result, _database.JsonOptions));
        command.Parameters.AddWithValue("$created", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (inserted)
        {
            _notifier.Notify(runId);
        }
        return inserted;
    }

    public async Task<bool> TryQueueClientToolContinuationAsync(
        string runId,
        string proposalId,
        CancellationToken cancellationToken = default)
    {
        // A resumed run stays Queued until it collects a result. A result saved in
        // that window must still requeue it; otherwise a suspension that already
        // found the result leaves the run Queued without any queue entry. A
        // duplicate entry is harmless: a resume without new data re-suspends.
        // Detached background results wake the run only at its completion barrier;
        // an active run collects them before its next model turn.
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE runs
            SET state = $queued, updated_at = $updated, error_code = NULL
            WHERE run_id = $run
              AND EXISTS (
                  SELECT 1
                  FROM client_tool_results result
                  WHERE result.run_id = $run
                    AND result.proposal_id = $proposal
              )
              AND (
                  state IN ($running, $waiting, $queued) AND EXISTS (
                      SELECT 1
                      FROM run_checkpoints checkpoint
                      WHERE checkpoint.run_id = $run
                        AND json_extract(checkpoint.checkpoint_json, '$.pendingProposalId') = $proposal
                  )
                  OR state IN ($waiting, $queued) AND EXISTS (
                      SELECT 1
                      FROM run_checkpoints checkpoint, json_each(checkpoint.checkpoint_json, '$.backgroundProcesses') process
                      WHERE checkpoint.run_id = $run
                        AND json_extract(checkpoint.checkpoint_json, '$.waitingForBackground') = 1
                        AND json_extract(process.value, '$.proposalId') = $proposal
                        AND COALESCE(json_extract(process.value, '$.delivered'), 0) = 0
                  )
              );
            """;
        command.Parameters.AddWithValue("$queued", RunState.Queued.ToString());
        command.Parameters.AddWithValue("$running", RunState.Running.ToString());
        command.Parameters.AddWithValue("$waiting", RunState.WaitingForClient.ToString());
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$updated", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var queued = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (queued) _notifier.Notify(runId);
        return queued;
    }

    public async Task SaveToolProposalAsync(ToolProposal proposal, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO client_tool_proposals(proposal_id, run_id, name, proposal_json, expires_at, created_at)
            VALUES($proposal, $run, $name, $json, $expires, $created);
            """;
        command.Parameters.AddWithValue("$proposal", proposal.ProposalId);
        command.Parameters.AddWithValue("$run", proposal.RunId);
        command.Parameters.AddWithValue("$name", proposal.Name);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(proposal, _database.JsonOptions));
        command.Parameters.AddWithValue("$expires", MissumAiDatabase.FormatTimestamp(proposal.ExpiresAt));
        command.Parameters.AddWithValue("$created", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<string>> QueueExpiredWaitingRunsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExtendLegacyClientProposalLifetimeAsync(connection, null, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The conditional UPDATE claims each waiting run only once. Replayed client
        // results and this sweep share the same queue and cannot restart terminal runs.
        command.CommandText = """
            UPDATE runs
            SET state = $queued, updated_at = $now
            WHERE state = $waiting AND run_id IN (
                SELECT run.run_id
                FROM runs run
                LEFT JOIN run_checkpoints checkpoint ON checkpoint.run_id = run.run_id
                LEFT JOIN client_tool_proposals proposal
                  ON proposal.run_id = run.run_id
                 AND proposal.proposal_id = json_extract(checkpoint.checkpoint_json, '$.pendingProposalId')
                WHERE run.state = $waiting AND (
                    proposal.expires_at <= $now AND NOT EXISTS (
                        SELECT 1 FROM client_tool_results result WHERE result.proposal_id = proposal.proposal_id
                    )
                )
                ORDER BY run.created_at
                LIMIT 64
            )
            RETURNING run_id;
            """;
        command.Parameters.AddWithValue("$queued", RunState.Queued.ToString());
        command.Parameters.AddWithValue("$waiting", RunState.WaitingForClient.ToString());
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(now));
        var runIds = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) runIds.Add(reader.GetString(0));
        return runIds;
    }

    private static async Task ExtendLegacyClientProposalLifetimeAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var ownedTransaction = transaction is null
            ? (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        transaction ??= ownedTransaction;
        // Before unbounded main runs, every non-Coding proposal received the same
        // implicit one-hour handoff deadline, independently of its execution limit.
        // Upgrade only that persisted signature and the current pending proposal;
        // explicit expirations, completed results and user cancellation stay intact.
        var changed = new List<(string RunId, string ProposalId)>();
        await using (var extend = connection.CreateCommand())
        {
            extend.Transaction = transaction;
            extend.CommandText = """
                UPDATE client_tool_proposals AS proposal
                SET expires_at = $unlimited,
                    proposal_json = json_set(proposal_json, '$.expiresAt', $unlimited)
                WHERE proposal_id IN (
                    -- Starts from the few open runs: this runs with every tool call, and the table keeps all earlier ones.
                    SELECT json_extract(checkpoint.checkpoint_json, '$.pendingProposalId')
                    FROM runs run
                    CROSS JOIN run_checkpoints checkpoint ON checkpoint.run_id = run.run_id
                    WHERE run.mode IN ('General', 'Auto')
                      AND run.state IN ('Queued', 'Running', 'WaitingForClient')
                  )
                  AND EXISTS (SELECT 1 FROM run_checkpoints checkpoint WHERE checkpoint.run_id = proposal.run_id
                      AND json_extract(checkpoint.checkpoint_json, '$.pendingProposalId') = proposal.proposal_id)
                  AND ABS((julianday(expires_at) - julianday(created_at)) * 86400.0 - 3600) <= 2
                  AND NOT EXISTS (SELECT 1 FROM client_tool_results result WHERE result.proposal_id = proposal.proposal_id)
                RETURNING run_id, proposal_id;
                """;
            extend.Parameters.AddWithValue("$unlimited", MissumAiDatabase.FormatTimestamp(DateTimeOffset.MaxValue));
            await using var reader = await extend.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                changed.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (runId, proposalId) in changed)
        {
            await using var replay = connection.CreateCommand();
            replay.Transaction = transaction;
            replay.CommandText = """
                UPDATE run_events
                SET data_json = json_set(data_json, '$.expiresAt', $unlimited)
                WHERE run_id = $run AND event_type = $type AND json_extract(data_json, '$.proposalId') = $proposal;
                """;
            replay.Parameters.AddWithValue("$unlimited", MissumAiDatabase.FormatTimestamp(DateTimeOffset.MaxValue));
            replay.Parameters.AddWithValue("$run", runId);
            replay.Parameters.AddWithValue("$type", RunEventTypes.ClientToolProposed);
            replay.Parameters.AddWithValue("$proposal", proposalId);
            _ = await replay.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ownedTransaction is not null)
            await ownedTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default) =>
        CancelAsync(runId, "run.cancelled", "client", cancellationToken);

    internal async Task<bool> CancelAsync(string runId, string errorCode, string reason, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE runs SET state = 'Cancelled', error_code = $error, updated_at = $now
            WHERE run_id = $run AND state IN ('Queued', 'Running', 'WaitingForClient');
            """;
        command.Parameters.AddWithValue("$error", errorCode);
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) return false;
        command.CommandText = """
            INSERT INTO run_events(run_id, event_type, data_json, created_at) VALUES($run, $event, json_object('reason', $reason), $now);
            DELETE FROM run_provider_retries WHERE run_id = $run;
            """;
        command.Parameters.AddWithValue("$event", RunEventTypes.RunCancelled);
        command.Parameters.AddWithValue("$reason", reason);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = "UPDATE client_tool_proposals SET expires_at = $now WHERE run_id = $run;";
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
        return true;
    }

    internal async Task<DateTimeOffset?> GetProviderRetryTimeAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT next_attempt_at FROM run_provider_retries WHERE run_id = $run;";
        command.Parameters.AddWithValue("$run", runId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string timestamp
            ? MissumAiDatabase.ParseTimestamp(timestamp) : null;
    }

    internal async Task<(long Attempt, DateTimeOffset NotBefore, TimeSpan Delay)?> ScheduleProviderRetryAsync(
        string runId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE runs SET state = 'Queued', error_code = NULL, updated_at = $now WHERE run_id = $run AND state IN ('Running', 'Queued');";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(now));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) return null;
        command.CommandText = "SELECT attempt FROM run_provider_retries WHERE run_id = $run;";
        var prior = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var attempt = prior is long value ? value + 1 : 1;
        var delay = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(attempt - 1, 6))));
        var notBefore = now + delay;
        command.CommandText = """
            INSERT INTO run_provider_retries(run_id, attempt, next_attempt_at) VALUES($run, $attempt, $next)
            ON CONFLICT(run_id) DO UPDATE SET attempt = $attempt, next_attempt_at = $next;
            """;
        command.Parameters.AddWithValue("$attempt", attempt);
        command.Parameters.AddWithValue("$next", MissumAiDatabase.FormatTimestamp(notBefore));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
        return (attempt, notBefore, delay);
    }

    internal async Task<IReadOnlyList<string>> QueueDueProviderRetriesAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE run_provider_retries SET next_attempt_at = NULL
            WHERE run_id IN (
                SELECT retry.run_id FROM run_provider_retries retry JOIN runs run ON run.run_id = retry.run_id
                WHERE run.state = 'Queued' AND retry.next_attempt_at <= $now
                ORDER BY retry.next_attempt_at LIMIT 64
            ) RETURNING run_id;
            """;
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(now));
        var runs = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) runs.Add(reader.GetString(0));
        return runs;
    }

    internal async Task ClearProviderRetryAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM run_provider_retries WHERE run_id = $run;";
        command.Parameters.AddWithValue("$run", runId);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores what the gateway added to a client result it already holds (the visual finding of a
    /// capture). Only an existing receipt of this run is rewritten.
    /// </summary>
    internal async Task ReplaceClientToolResultAsync(string runId, ClientToolResult result,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE client_tool_results SET result_json = $result WHERE proposal_id = $proposal AND run_id = $run;";
        command.Parameters.AddWithValue("$proposal", result.ProposalId);
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(result, _database.JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ClientToolResult?> GetClientToolResultAsync(
        string proposalId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT result_json FROM client_tool_results WHERE proposal_id = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json is null ? null : JsonSerializer.Deserialize<ClientToolResult>(json, _database.JsonOptions);
    }

    public async Task DeleteClientToolExchangeAsync(
        string runId,
        string proposalId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var result = connection.CreateCommand())
        {
            result.Transaction = transaction;
            result.CommandText = "DELETE FROM client_tool_results WHERE proposal_id = $proposal AND run_id = $run;";
            result.Parameters.AddWithValue("$proposal", proposalId);
            result.Parameters.AddWithValue("$run", runId);
            _ = await result.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await using (var proposal = connection.CreateCommand())
        {
            proposal.Transaction = transaction;
            proposal.CommandText = "DELETE FROM client_tool_proposals WHERE proposal_id = $proposal AND run_id = $run;";
            proposal.Parameters.AddWithValue("$proposal", proposalId);
            proposal.Parameters.AddWithValue("$run", runId);
            _ = await proposal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ToolProposal?> GetToolProposalAsync(
        string proposalId,
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT proposal_json FROM client_tool_proposals
            WHERE proposal_id = $proposal AND run_id = $run;
            """;
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$run", runId);
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json is null ? null : JsonSerializer.Deserialize<ToolProposal>(json, _database.JsonOptions);
    }

    public async Task SaveCheckpointAsync(
        string runId,
        AgentRunCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        checkpoint = Missum.Ai.Server.Core.Coding.CodingPlanFormat.UpgradeCheckpoint(checkpoint);
        var visibleSteeringOffset = 0;
        if (checkpoint.AppliedSteeringSequence > 0
            && (await GetPendingSteeringAsync(runId, cancellationToken).ConfigureAwait(false))
                .Any(input => input.Sequence <= checkpoint.AppliedSteeringSequence))
        {
            var rawVisible = Missum.Ai.Server.Core.Coding.CodingTextReconciler.Project(
                await GetVisibleTextEventsAsync(runId, 0, cancellationToken).ConfigureAwait(false));
            var rawOffset = Math.Clamp(checkpoint.VisibleTextLength ?? 0, 0, rawVisible.Length);
            visibleSteeringOffset = RunVisibleText.Canonicalize(rawVisible[..rawOffset]).Length;
        }
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO run_checkpoints(run_id, checkpoint_json, updated_at)
            SELECT $run, $json, $updated WHERE EXISTS (
                SELECT 1 FROM runs WHERE run_id = $run AND state IN ('Queued','Running','WaitingForClient','Interrupted'))
            ON CONFLICT(run_id) DO UPDATE SET
                checkpoint_json = excluded.checkpoint_json,
                updated_at = excluded.updated_at
            WHERE EXISTS (SELECT 1 FROM runs WHERE run_id = $run AND state IN ('Queued','Running','WaitingForClient','Interrupted'));
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
            SELECT $run, 'run.steering.applied', json_set(COALESCE((SELECT data_json FROM run_events e WHERE e.run_id=run_steering_inputs.run_id AND e.event_type='run.steering.accepted' AND json_extract(e.data_json,'$.inputId')=run_steering_inputs.input_id ORDER BY e.id DESC LIMIT 1), json_object('inputId',input_id,'sequence',sequence,'sessionId',session_id,'text',text)), '$.visibleTextOffset', $offset), $updated
            FROM run_steering_inputs
            WHERE run_id = $run AND sequence <= $steering AND applied_at IS NULL
                AND EXISTS (SELECT 1 FROM runs WHERE run_id = $run AND state IN ('Queued','Running','WaitingForClient','Interrupted'))
            ORDER BY sequence;
            UPDATE run_steering_inputs SET applied_at = $updated
            WHERE run_id = $run AND sequence <= $steering AND applied_at IS NULL
                AND EXISTS (SELECT 1 FROM runs WHERE run_id = $run AND state IN ('Queued','Running','WaitingForClient','Interrupted'));
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(checkpoint, _database.JsonOptions));
        command.Parameters.AddWithValue("$updated", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$steering", checkpoint.AppliedSteeringSequence);
        command.Parameters.AddWithValue("$offset", visibleSteeringOffset);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
    }

    public async Task<AgentRunCheckpoint?> GetCheckpointAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT checkpoint_json FROM run_checkpoints WHERE run_id = $run;";
        command.Parameters.AddWithValue("$run", runId);
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        var checkpoint = json is null ? null : DeserializeSessionCheckpoint(json);
        return checkpoint is null ? null : await RestoreMissingPlanReceiptsAsync(runId, checkpoint, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<AgentRunCheckpoint?> GetSessionContextAsync(
        string currentRunId, RunRequest request, CancellationToken cancellationToken = default)
        => (await GetCodingSessionContextWithSourceAsync(currentRunId, request, cancellationToken).ConfigureAwait(false))?.Checkpoint;

    internal async Task<(AgentRunCheckpoint Checkpoint, string SourceRunId, bool WasInterrupted)?> GetCodingSessionContextWithSourceAsync(
        string currentRunId, RunRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Mode != RunMode.Coding || request.CodingOptions?.ContinueSessionContext != true
            || string.IsNullOrWhiteSpace(request.SessionId) || string.IsNullOrWhiteSpace(request.CodingOptions.WorkspacePath)) return null;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.run_id, COALESCE(c.checkpoint_json, live.checkpoint_json), r.state FROM runs r
            LEFT JOIN coding_session_contexts c ON c.run_id = r.run_id LEFT JOIN run_checkpoints live ON live.run_id = r.run_id
            WHERE r.run_id != $run AND r.mode = 'Coding' AND r.state IN ('Completed','Failed','Cancelled','Interrupted')
                AND COALESCE(c.checkpoint_json, live.checkpoint_json) IS NOT NULL
                AND json_extract(r.request_json, '$.sessionId') = $session
                AND json_extract(r.request_json, '$.codingOptions.workspacePath') = $workspace COLLATE NOCASE
                AND r.created_at < (SELECT created_at FROM runs WHERE run_id = $run)
            ORDER BY r.created_at DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$run", currentRunId);
        command.Parameters.AddWithValue("$session", request.SessionId);
        command.Parameters.AddWithValue("$workspace", request.CodingOptions.WorkspacePath);
        string previousRun;
        AgentRunCheckpoint? checkpoint;
        bool interrupted;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            previousRun = reader.GetString(0);
            checkpoint = DeserializeSessionCheckpoint(reader.GetString(1));
            interrupted = reader.GetString(2) != "Completed";
        }
        if (checkpoint is null) return null;
        checkpoint = await RestoreMissingPlanReceiptsAsync(previousRun, checkpoint, cancellationToken).ConfigureAwait(false);
        return (interrupted ? RestoreInterruptedVisibleTail(checkpoint,
            await GetContinuationEventsAsync(previousRun, 0, cancellationToken).ConfigureAwait(false)) : checkpoint,
            previousRun, interrupted);
    }

    internal async Task<GeneralSessionContextSnapshot?> GetGeneralSessionContextAsync(
        string currentRunId, RunRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Mode == RunMode.Coding || string.IsNullOrWhiteSpace(request.SessionId)) return null;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The table predates General continuation. Its rows are run-scoped and
        // cascade with the run; retaining the name avoids rewriting user data.
        command.CommandText = """
            SELECT r.run_id, COALESCE(c.checkpoint_json, live.checkpoint_json), r.request_json, r.state
            FROM runs r LEFT JOIN coding_session_contexts c ON r.run_id = c.run_id
            LEFT JOIN run_checkpoints live ON live.run_id=r.run_id
            WHERE r.run_id != $run AND r.mode IN ('Auto','General') AND r.state IN ('Completed','Failed','Cancelled','Interrupted')
                AND json_extract(r.request_json, '$.sessionId') = $session AND COALESCE(c.checkpoint_json, live.checkpoint_json) IS NOT NULL
                AND r.created_at < (SELECT created_at FROM runs WHERE run_id = $run)
            ORDER BY r.created_at DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$run", currentRunId);
        command.Parameters.AddWithValue("$session", request.SessionId);
        string previousRun;
        AgentRunCheckpoint? checkpoint;
        RunRequest? previousRequest;
        bool interrupted;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            previousRun = reader.GetString(0);
            checkpoint = DeserializeSessionCheckpoint(reader.GetString(1));
            previousRequest = DeserializeRequest(reader.GetString(2), _database.JsonOptions);
            interrupted = reader.GetString(3) != "Completed";
        }
        if (checkpoint is null || previousRequest is null) return null;
        var text = new System.Text.StringBuilder();
        var journal = await GetContinuationEventsAsync(previousRun, 0, cancellationToken).ConfigureAwait(false);
        foreach (var item in journal)
        {
            if (item.Type != RunEventTypes.TextDelta || !item.Data.TryGetProperty("delta", out var delta)
                || delta.ValueKind != JsonValueKind.String) continue;
            if (item.Data.TryGetProperty("agentId", out var agentId) && agentId.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(agentId.GetString())) continue;
            if (item.Data.TryGetProperty("replaceFrom", out var replace) && replace.TryGetInt32(out var offset))
            {
                if (offset < 0 || offset > text.Length) return null;
                text.Length = offset;
            }
            text.Append(delta.GetString());
        }
        var rawVisible = text.ToString();
        var visible = RunVisibleText.Canonicalize(rawVisible);
        var history = previousRequest.Messages.ToList();
        var segmentStart = 0;
        foreach (var item in journal.Where(item => item.Type == RunSteeringEventTypes.Applied))
        {
            var steering = item.Data.Deserialize<RunSteeringEvent>(_database.JsonOptions);
            if (steering?.VisibleTextOffset is not { } offset || offset < segmentStart || offset > visible.Length) return null;
            var segment = visible[segmentStart..offset];
            if (!string.IsNullOrWhiteSpace(segment)) history.Add(new("assistant", [new("text", Text: segment)]));
            history.Add(new("user", [new("text", Text: string.IsNullOrWhiteSpace(steering.ContextText) ? steering.Text : steering.Text + "\n\n" + steering.ContextText)]));
            segmentStart = offset;
        }
        // The persisted request remains the immutable Create idempotency binding.
        // For session continuation compare the client's logical, steered history.
        return new(interrupted ? RestoreInterruptedVisibleTail(checkpoint, journal) : checkpoint,
            previousRequest with { Messages = history }, visible[segmentStart..], interrupted, previousRun);
    }

    private static AgentRunCheckpoint RestoreInterruptedVisibleTail(AgentRunCheckpoint checkpoint, IReadOnlyList<RunEvent> journal)
    {
        // A response can become visible immediately before Stop wins the
        // checkpoint race. Retain it as historical text, never as an executable
        // partial tool call. The already committed prompt remains unchanged.
        if (checkpoint.StreamingTurnStartEventId is not { } start || checkpoint.ActiveToolCalls is { Count: > 0 })
            return checkpoint;
        var nativeTail = journal.LastOrDefault(item => item.Id > start
            && item.Type == RunProcessor.InterruptedTurnEventType
            && item.Data.TryGetProperty("turnStartEventId", out var boundary)
            && boundary.TryGetInt64(out var value) && value == start);
        if (nativeTail is not null)
        {
            var content = nativeTail.Data.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString() : null;
            var reasoning = nativeTail.Data.TryGetProperty("reasoningContent", out var thought) && thought.ValueKind == JsonValueKind.String
                ? thought.GetString() : null;
            var exactNativeTailRecovered = nativeTail.Data.TryGetProperty("exactNativeTailRecovered", out var exact)
                && exact.ValueKind == JsonValueKind.True;
            // These are already parsed provider text/reasoning channels. Keep
            // their exact bytes without publishing a partial user-facing answer.
            // Never infer tool calls from an interrupted stream fragment.
            // Even an empty exact native tail closes the already evaluated
            // assistant prefix. Omitting that historical turn would replace it
            // with the next user turn and require a native cache rewind.
            if (exactNativeTailRecovered || !string.IsNullOrEmpty(content) || !string.IsNullOrEmpty(reasoning))
                return checkpoint with
                {
                    Messages = [.. checkpoint.Messages, new("assistant", content ?? string.Empty, ReasoningContent: reasoning),
                        new("user", "MISSUM_INTERRUPTED_MODEL_TURN\nVorherige Modellrunde wurde unterbrochen. "
                            + "Der historische Text ist unvollständig; daraus keinen erfolgreichen Werkzeugaufruf ableiten. "
                            + "Der neue Nutzerauftrag ist maßgeblich.")],
                    StreamingTurnStartEventId = null,
                };
        }
        var tail = Missum.Ai.Server.Core.Coding.CodingTextReconciler.Project(
            journal.Where(item => item.Id > start).ToArray(), checkpoint.VisibleTextLength ?? 0);
        return string.IsNullOrWhiteSpace(tail) ? checkpoint : checkpoint with
        {
            Messages = [.. checkpoint.Messages, new("assistant", tail)],
            StreamingTurnStartEventId = null,
        };
    }

    public async Task DeleteCheckpointAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO coding_session_contexts(run_id, checkpoint_json)
            SELECT c.run_id, c.checkpoint_json FROM run_checkpoints c JOIN runs r ON r.run_id = c.run_id
            WHERE c.run_id = $run AND (
                (r.mode = 'Coding' AND json_extract(r.request_json, '$.codingOptions.workspacePath') IS NOT NULL)
                OR (r.mode IN ('Auto','General') AND json_extract(r.request_json, '$.sessionId') IS NOT NULL))
            ON CONFLICT(run_id) DO UPDATE SET checkpoint_json = excluded.checkpoint_json;
            DELETE FROM run_checkpoints WHERE run_id = $run;
            """;
        command.Parameters.AddWithValue("$run", runId);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<RunSnapshot?> FindByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.run_id, r.state, r.mode, r.selected_model, r.session_title,
                   COALESCE(MAX(e.id), 0), r.created_at, r.updated_at, r.error_code
            FROM runs r
            LEFT JOIN run_events e ON e.run_id = r.run_id
            WHERE r.idempotency_key = $key
            GROUP BY r.run_id;
            """;
        command.Parameters.AddWithValue("$key", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSnapshot(reader)
            : null;
    }

    private static RunSnapshot ReadSnapshot(SqliteDataReader reader) => new(
        reader.GetString(0),
        Enum.Parse<RunState>(reader.GetString(1), ignoreCase: false),
        ReadRunMode(reader.GetString(2)),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetInt64(5),
        MissumAiDatabase.ParseTimestamp(reader.GetString(6)),
        MissumAiDatabase.ParseTimestamp(reader.GetString(7)),
        reader.IsDBNull(8) ? null : reader.GetString(8));

    private static RunMode ReadRunMode(string value) =>
        string.Equals(value, "Code", StringComparison.OrdinalIgnoreCase)
            ? RunMode.General
            : Enum.Parse<RunMode>(value, ignoreCase: false);

    private AgentRunCheckpoint? DeserializeSessionCheckpoint(string json)
    {
        using var document = JsonDocument.Parse(json);
        // Old checkpoints can contain knowledge from other sessions, including
        // already condensed summaries. Rebuild from this session's chat history.
        if (!document.RootElement.TryGetProperty("contextScope", out var scope)
            || scope.GetString() != "session-v3") return null;
        var checkpoint = JsonSerializer.Deserialize<AgentRunCheckpoint>(json, _checkpointJsonOptions);
        if (checkpoint is not null) checkpoint = Missum.Ai.Server.Core.Coding.CodingPlanFormat.UpgradeCheckpoint(checkpoint);
        if (checkpoint is null || !document.RootElement.TryGetProperty("specializedAgent", out var retired)
            || retired.ValueKind != JsonValueKind.Object) return checkpoint;

        var messages = new List<LmChatMessage>(checkpoint.Messages.Count);
        var discardResponse = false;
        foreach (var message in checkpoint.Messages)
        {
            if (message is { Role: "user", Content: { } text }
                && (text.StartsWith("[MISSUM_SPECIALIZED_AGENT_REVIEW]", StringComparison.Ordinal)
                    || text.StartsWith("[MISSUM_SPECIALIZED_AGENT_DECISION]", StringComparison.Ordinal)))
            {
                discardResponse = true;
                continue;
            }
            if (!discardResponse || message.Role != "assistant") messages.Add(message);
            discardResponse = false;
        }
        var completedMain = retired.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String
            && phase.GetString() is "review" or "decision" or "handoff" or "completed";
        var mainContent = completedMain
            ? retired.TryGetProperty("lastMainContent", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString() : string.Empty
            : null;
        return checkpoint with { Messages = messages, RetiredReviewMainContent = mainContent };
    }

    private static RunRequest? DeserializeRequest(string json, JsonSerializerOptions options)
    {
        try
        {
            return JsonSerializer.Deserialize<RunRequest>(json, options);
        }
        catch (JsonException)
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root is null) throw;
            var changed = root.Remove("projectContext");
            changed |= root.Remove("specializedAgent");
            changed |= root.Remove("avatar");
            if (string.Equals(root["mode"]?.GetValue<string>(), "code", StringComparison.OrdinalIgnoreCase))
            {
                root["mode"] = "general";
                _ = root.Remove("preferredCodeModelId");
                changed = true;
            }
            // Stored requests remain readable after feature removal. This does
            // not permit retired options or capabilities on new API requests.
            if (root["codingOptions"] is JsonObject coding)
            {
                changed |= coding.Remove("specialists");
                changed |= coding.Remove("maximumSpecialists");
            }
            if (root["clientCapabilities"] is JsonArray capabilities)
                for (var index = capabilities.Count - 1; index >= 0; index--)
                    if (string.Equals(capabilities[index]?.GetValue<string>(), "coding.agents", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(capabilities[index]?.GetValue<string>(), "project.history", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(capabilities[index]?.GetValue<string>(), "company", StringComparison.OrdinalIgnoreCase))
                    { capabilities.RemoveAt(index); changed = true; }
            if (!changed) throw;
            return JsonSerializer.Deserialize<RunRequest>(root.ToJsonString(), options);
        }
    }

    internal async Task<bool> HasProposalEventAsync(string runId, string proposalId, CancellationToken token)
    {
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM run_events WHERE run_id=$run AND event_type=$type AND json_extract(data_json, '$.proposalId')=$proposal)";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$type", Missum.Ai.Contracts.RunEventTypes.ClientToolProposed);
        command.Parameters.AddWithValue("$proposal", proposalId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

}
