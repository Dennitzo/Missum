using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Data;
using Missum.Ai.Server.Core.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunRepository
{
    internal async Task<bool> IsTerminalStateAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM runs WHERE run_id = $run AND state IN ('Completed', 'Failed', 'Cancelled', 'Interrupted'));";
        command.Parameters.AddWithValue("$run", runId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    internal Task<RunSnapshot?> FindSubagentByOperationAsync(string operationId, CancellationToken cancellationToken = default) =>
        FindByIdempotencyKeyAsync("subagent:" + operationId, cancellationToken);

    /// <summary>The durable child and its exact context fork commit together.</summary>
    internal async Task<RunSnapshot> CreateSubagentAsync(RunRequest request, AgentRunCheckpoint checkpoint,
        string operationId, CancellationToken cancellationToken = default)
    {
        if (request.Subagent is null) throw new ArgumentException("A subagent relation is required.", nameof(request));
        if (await FindSubagentByOperationAsync(operationId, cancellationToken).ConfigureAwait(false) is { } prior)
            return prior;
        var now = DateTimeOffset.UtcNow;
        var runId = $"run-{Guid.NewGuid():N}";
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO runs(run_id, idempotency_key, state, mode, request_json, selected_model, created_at, updated_at)
            VALUES($run, $key, 'Queued', $mode, $request, $model, $now, $now);
            INSERT INTO run_checkpoints(run_id, checkpoint_json, updated_at) VALUES($run, $checkpoint, $now);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$key", "subagent:" + operationId);
        command.Parameters.AddWithValue("$mode", request.Mode.ToString());
        command.Parameters.AddWithValue("$request", JsonSerializer.Serialize(request, _database.JsonOptions));
        command.Parameters.AddWithValue("$checkpoint", JsonSerializer.Serialize(checkpoint, _checkpointJsonOptions));
        command.Parameters.AddWithValue("$model", (object?)checkpoint.SelectedModelId ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(now));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RunSnapshot(runId, RunState.Queued, request.Mode, checkpoint.SelectedModelId, null, 0, now, now);
    }

    internal async Task<IReadOnlyList<(RunSnapshot Snapshot, RunRequest Request)>> GetSubagentRunsAsync(
        string? parentRunId = null, bool activeOnly = false, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT run_id, request_json FROM runs
            WHERE json_extract(request_json, '$.subagent.parentRunId') IS NOT NULL
              AND ($parent IS NULL OR json_extract(request_json, '$.subagent.parentRunId') = $parent)
              AND ($active = 0 OR state IN ('Queued', 'Running', 'WaitingForClient'))
            ORDER BY created_at;
            """;
        command.Parameters.AddWithValue("$parent", (object?)parentRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("$active", activeOnly ? 1 : 0);
        var requests = new List<(string RunId, RunRequest Request)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                if (DeserializeRequest(reader.GetString(1), _database.JsonOptions) is { } request)
                    requests.Add((reader.GetString(0), request));
        var results = new List<(RunSnapshot Snapshot, RunRequest Request)>();
        foreach (var (runId, request) in requests)
            if (await GetAsync(runId, cancellationToken).ConfigureAwait(false) is { } snapshot)
                results.Add((snapshot, request));
        return results;
    }

    internal async Task<long> GetSubagentForwardCursorAsync(string parentRunId, string childRunId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE((SELECT CAST(json_extract(data_json, '$.event.id') AS INTEGER)
                FROM run_events INDEXED BY ix_run_events_run_type_id WHERE run_id = $parent AND event_type = $type
                  AND json_extract(data_json, '$.runId') = $child
                ORDER BY id DESC LIMIT 1), 0);
            """;
        command.Parameters.AddWithValue("$parent", parentRunId);
        command.Parameters.AddWithValue("$child", childRunId);
        command.Parameters.AddWithValue("$type", RunEventTypes.SubagentEvent);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Replay-safe parent relay preserves the child's original event and run identity. A child's events are forwarded
    /// in their order, so its newest forwarded event decides what is still missing. Searching all of them for every
    /// event would slow down with each piece of reasoning text a long child run writes.
    /// </summary>
    internal async Task<bool> ForwardSubagentEventAsync(SubagentForwardedEvent forwarded,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await ForwardSubagentEventOnceAsync(forwarded, cancellationToken).ConfigureAwait(false); }
            catch (SqliteException exception) when (IsTransientLock(exception) && attempt < LockAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ForwardSubagentEventOnceAsync(SubagentForwardedEvent forwarded, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
            SELECT $parent, $type, $data, $now WHERE $eventId > COALESCE((
                SELECT CAST(json_extract(data_json, '$.event.id') AS INTEGER)
                FROM run_events INDEXED BY ix_run_events_run_type_id WHERE run_id = $parent AND event_type = $type
                  AND json_extract(data_json, '$.runId') = $child
                ORDER BY id DESC LIMIT 1), 0);
            """;
        command.Parameters.AddWithValue("$parent", forwarded.ParentRunId);
        command.Parameters.AddWithValue("$child", forwarded.RunId);
        command.Parameters.AddWithValue("$eventId", forwarded.Event.Id);
        command.Parameters.AddWithValue("$type", RunEventTypes.SubagentEvent);
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(forwarded, _database.JsonOptions));
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var added = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (added) _notifier.Notify(forwarded.ParentRunId);
        return added;
    }

    internal async Task EnsureSubagentLifecycleEventAsync(string eventType, SubagentRunEvent data,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
            SELECT $parent, $type, $data, $now WHERE NOT EXISTS (
                SELECT 1 FROM run_events WHERE run_id = $parent AND event_type = $type
                  AND json_extract(data_json, '$.runId') = $child
                  AND json_extract(data_json, '$.state') = $state);
            """;
        command.Parameters.AddWithValue("$parent", data.ParentRunId);
        command.Parameters.AddWithValue("$child", data.RunId);
        command.Parameters.AddWithValue("$type", eventType);
        command.Parameters.AddWithValue("$state", JsonNamingPolicy.CamelCase.ConvertName(data.State.ToString()));
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(data, _database.JsonOptions));
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1) _notifier.Notify(data.ParentRunId);
    }

    /// <summary>Saves where a child works now and tells the main run's stream. The stored request stays otherwise unchanged.</summary>
    internal async Task SaveSubagentPlacementAsync(string runId, SubagentRunContext relation, SubagentRunEvent lifecycle,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The main run can already be gone from the history; its child then has no stream to tell.
        command.CommandText = """
            UPDATE runs SET request_json = json_set(request_json, '$.subagent.runtimeInstanceId', $instance,
                '$.subagent.gpuIndex', $gpu, '$.subagent.placement', $placement), updated_at = $now
            WHERE run_id = $run AND json_extract(request_json, '$.subagent') IS NOT NULL;
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
            SELECT run_id, $type, $data, $now FROM runs WHERE run_id = $parent;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$parent", relation.ParentRunId);
        command.Parameters.AddWithValue("$instance", (object?)relation.RuntimeInstanceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$gpu", (object?)relation.GpuIndex ?? DBNull.Value);
        command.Parameters.AddWithValue("$placement", (object?)relation.Placement ?? DBNull.Value);
        command.Parameters.AddWithValue("$type", RunEventTypes.SubagentUpdated);
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(lifecycle, _database.JsonOptions));
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(relation.ParentRunId);
    }

    internal async Task<bool> HasConsumedSubagentResultAsync(string parentRunId, string childRunId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM run_events WHERE run_id = $parent AND event_type = $type
                AND json_extract(data_json, '$.runId') = $child);
            """;
        command.Parameters.AddWithValue("$parent", parentRunId);
        command.Parameters.AddWithValue("$child", childRunId);
        command.Parameters.AddWithValue("$type", SubagentToolNames.ResultConsumedEvent);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>A result is consumed only after its receipt exists in a committed parent checkpoint.</summary>
    internal async Task<bool> TryConsumeSubagentResultAsync(string parentRunId, string childRunId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT checkpoint.checkpoint_json, child.state, json_extract(child.request_json, '$.subagent.agentId')
            FROM run_checkpoints checkpoint JOIN runs parent ON parent.run_id = checkpoint.run_id
            JOIN runs child ON child.run_id = $child
            WHERE checkpoint.run_id = $parent
              AND parent.state IN ('Queued', 'Running', 'WaitingForClient')
              AND (json_extract(child.request_json, '$.subagent.parentRunId') = $parent
                OR EXISTS (SELECT 1 FROM run_events adopted, json_each(adopted.data_json, '$.children') listed
                    WHERE adopted.run_id = $parent AND adopted.event_type = 'subagent.continuationState'
                      AND json_extract(adopted.data_json, '$.sourceParentRunId') = json_extract(child.request_json, '$.subagent.parentRunId')
                      AND json_extract(listed.value, '$.runId') = $child))
              AND child.state IN ('Completed', 'Failed', 'Cancelled', 'Interrupted');
            """;
        command.Parameters.AddWithValue("$parent", parentRunId);
        command.Parameters.AddWithValue("$child", childRunId);
        string checkpointJson;
        string agentId;
        RunState state;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return false;
            checkpointJson = reader.GetString(0);
            state = Enum.Parse<RunState>(reader.GetString(1));
            agentId = reader.GetString(2);
        }
        var checkpoint = DeserializeSessionCheckpoint(checkpointJson);
        if (checkpoint?.Messages.Any(message => HoldsFinalSubagentReceipt(message, childRunId)) != true) return false;
        command.CommandText = """
            INSERT INTO run_events(run_id, event_type, data_json, created_at)
            SELECT $parent, $type, $data, $now WHERE NOT EXISTS (
                SELECT 1 FROM run_events WHERE run_id = $parent AND event_type = $type
                  AND json_extract(data_json, '$.runId') = $child);
            """;
        command.Parameters.AddWithValue("$type", SubagentToolNames.ResultConsumedEvent);
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(new { runId = childRunId, agentId, state }, _database.JsonOptions));
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var added = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (added) _notifier.Notify(parentRunId);
        return true;
    }

    /// <summary>
    /// Whether this message is or lists the result of exactly this ended child. A list collected during a pause can
    /// name a child that still works next to one that has ended.
    /// </summary>
    private static bool HoldsFinalSubagentReceipt(LmChatMessage message, string childRunId)
    {
        if (message.Content is not { } content || !content.Contains(childRunId, StringComparison.Ordinal)) return false;
        var collected = message.Role == "user" && content.StartsWith(SubagentToolNames.ResultContextMarker, StringComparison.Ordinal);
        if (!collected && message.Role != "tool") return false;
        try
        {
            // The collected results follow their introduction as one line.
            using var json = JsonDocument.Parse(collected ? content[(content.LastIndexOf('\n') + 1)..] : content);
            return json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement.EnumerateArray().Any(IsFinal) : IsFinal(json.RootElement);
        }
        catch (JsonException) { return false; }

        bool IsFinal(JsonElement receipt) => receipt.ValueKind == JsonValueKind.Object
            && receipt.TryGetProperty("runId", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == childRunId
            && receipt.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
            && SubagentToolNames.IsEndedStatus(status.GetString());
    }
}
