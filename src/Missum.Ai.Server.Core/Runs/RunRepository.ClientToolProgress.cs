using System.Globalization;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Data;
using Microsoft.Data.Sqlite;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunRepository
{
    public const int MaximumCommandProgressCharacters = 65_536;
    private const string TerminalProcessStopReason = "Der zugehörige AI-Lauf ist beendet. Der Hintergrundprozess wird kontrolliert beendet.";

    public async Task<ClientToolProgress?> GetClientToolProgressAsync(string runId, string proposalId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT progress_json FROM client_tool_progress WHERE run_id=$run AND proposal_id=$proposal;";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string json
            ? JsonSerializer.Deserialize<ClientToolProgress>(json, _database.JsonOptions) : null;
    }

    public async Task<ClientToolProgressResponse> SaveClientToolProgressAsync(string runId, ClientToolProgress progress,
        CancellationToken cancellationToken = default)
    {
        ValidateCommandProgress(progress);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (!await IsOpenOwnedProcessAsync(connection, transaction, runId, progress.ProposalId, cancellationToken).ConfigureAwait(false))
        {
            // A finished, failed or cancelled run cannot collect further results. Its still
            // running own processes (for example background processes) receive a stop instead.
            if (await IsTerminalRunProcessAsync(connection, transaction, runId, progress.ProposalId, cancellationToken).ConfigureAwait(false))
            {
                var stop = await ReadCommandStopAsync(connection, transaction, runId, progress.ProposalId, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return stop.StopRequested ? stop : new(true, TerminalProcessStopReason);
            }
            throw new InvalidOperationException("Fortschritt gehört nicht zu einem offenen eigenen Prozess dieses Laufs.");
        }
        await using (var prior = connection.CreateCommand())
        {
            prior.Transaction = transaction;
            prior.CommandText = "SELECT revision,progress_json FROM client_tool_progress WHERE proposal_id=$proposal AND run_id=$run;";
            prior.Parameters.AddWithValue("$proposal", progress.ProposalId);
            prior.Parameters.AddWithValue("$run", runId);
            await using var reader = await prior.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var previousRevision = reader.GetInt64(0);
                var previousJson = reader.GetString(1);
                if (previousRevision == progress.Revision
                    && reader.GetString(1) != JsonSerializer.Serialize(progress, _database.JsonOptions))
                    throw new ArgumentException("Dieselbe Fortschrittsrevision darf keinen anderen Inhalt enthalten.");
                if (previousRevision >= progress.Revision)
                {
                    // Replayed and older observations cannot replace newer process state.
                    await reader.DisposeAsync().ConfigureAwait(false);
                    await ApplyPendingHumanSteeringStopAsync(connection, transaction, runId, progress.ProposalId,
                        cancellationToken).ConfigureAwait(false);
                    var previousResponse = await ReadCommandStopAsync(connection, transaction, runId, progress.ProposalId, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return previousResponse;
                }
                var previous = JsonSerializer.Deserialize<ClientToolProgress>(previousJson, _database.JsonOptions)!;
                if (progress.ElapsedMilliseconds < previous.ElapsedMilliseconds
                    || progress.ProcessId is { } pid && previous.ProcessId is { } priorPid && pid != priorPid)
                    throw new ArgumentException("Prozessfortschritt darf weder Zeit zurücksetzen noch seine Prozesskennung wechseln.");
            }
        }
        await using (var save = connection.CreateCommand())
        {
            save.Transaction = transaction;
            save.CommandText = """
                INSERT INTO client_tool_progress(proposal_id,run_id,revision,progress_json,updated_at)
                VALUES($proposal,$run,$revision,$json,$now)
                ON CONFLICT(proposal_id) DO UPDATE SET revision=excluded.revision,
                    progress_json=excluded.progress_json,updated_at=excluded.updated_at;
                """;
            save.Parameters.AddWithValue("$proposal", progress.ProposalId);
            save.Parameters.AddWithValue("$run", runId);
            save.Parameters.AddWithValue("$revision", progress.Revision);
            save.Parameters.AddWithValue("$json", JsonSerializer.Serialize(progress, _database.JsonOptions));
            save.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            await save.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        // Human steering changes the work the model is expected to perform. A
        // published command has already crossed the execution boundary, so keep
        // its ownership and terminate only that process tree through the normal
        // client stop receipt. The final command result is collected before the
        // steering text is applied to the model context. Only the still pending
        // dispatch is affected; detached background processes keep running.
        await ApplyPendingHumanSteeringStopAsync(connection, transaction, runId, progress.ProposalId,
            cancellationToken).ConfigureAwait(false);
        await ApplyRuntimeLimitStopAsync(connection, transaction, runId, progress, cancellationToken).ConfigureAwait(false);
        var response = await ReadCommandStopAsync(connection, transaction, runId, progress.ProposalId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(runId);
        return response;
    }

    public async Task<bool> RequestClientToolStopAsync(string runId, string proposalId, string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 2000) throw new ArgumentException("Ein Prozessstopp benötigt eine kurze konkrete Begründung.");
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var ownership = connection.CreateCommand())
        {
            ownership.Transaction = transaction;
            ownership.CommandText = "SELECT COUNT(*) FROM client_tool_proposals WHERE run_id=$run AND proposal_id=$proposal AND name IN ("
                + BackgroundProcessPolicy.SqlDetachableTools + ");";
            ownership.Parameters.AddWithValue("$run", runId);
            ownership.Parameters.AddWithValue("$proposal", proposalId);
            if (Convert.ToInt64(await ownership.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("Der angeforderte Prozess gehört nicht zu diesem Lauf.");
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A process may not have reported any progress yet. The placeholder (revision 0)
        // carries the stop request to its first heartbeat; real revisions start at 1.
        command.CommandText = """
            INSERT INTO client_tool_progress(proposal_id,run_id,revision,progress_json,stop_requested,stop_reason,updated_at)
            SELECT $proposal,$run,0,$placeholder,1,$reason,$now
            WHERE EXISTS(SELECT 1 FROM runs WHERE run_id=$run AND state IN ('Queued','Running','WaitingForClient'))
              AND NOT EXISTS(SELECT 1 FROM client_tool_results WHERE run_id=$run AND proposal_id=$proposal)
            ON CONFLICT(proposal_id) DO UPDATE SET stop_requested=1, stop_reason=excluded.stop_reason
            WHERE client_tool_progress.stop_requested=0 AND client_tool_progress.run_id=excluded.run_id;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$placeholder", JsonSerializer.Serialize(
            new ClientToolProgress(proposalId, 0, 0, string.Empty, string.Empty, false), _database.JsonOptions));
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (changed) _notifier.Notify(runId);
        return changed;
    }

    internal async Task<(bool StopRequested, string? Reason)> GetClientToolStopAsync(string runId, string proposalId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT stop_requested,stop_reason FROM client_tool_progress WHERE run_id=$run AND proposal_id=$proposal;";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetInt64(0) != 0, reader.IsDBNull(1) ? null : reader.GetString(1)) : (false, null);
    }

    internal async Task<bool> RequestPendingCommandStopForSteeringAsync(string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT json_extract(checkpoint_json,'$.pendingProposalId') FROM run_checkpoints WHERE run_id=$run;";
        command.Parameters.AddWithValue("$run", runId);
        var proposalId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        var changed = proposalId is not null && await ApplyPendingHumanSteeringStopAsync(connection, transaction,
            runId, proposalId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    internal async Task<bool> TryQueueClientToolProgressAsync(string runId, string proposalId,
        CancellationToken cancellationToken = default)
    {
        // Heartbeats arrive every few seconds. Only two decisions need the suspended
        // run: the pending process reached its background grace period, or a
        // monitored command is due exactly by CommandMonitoringPolicy.IsDue. Any
        // other wake-up would only re-suspend the run and widen result races.
        // Detached background processes are never the pending proposal and never wake it.
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE runs SET state='Queued',updated_at=$now
            WHERE run_id=$run AND state='WaitingForClient'
              AND NOT EXISTS (SELECT 1 FROM client_tool_results WHERE run_id=$run AND proposal_id=$proposal)
              AND EXISTS (SELECT 1 FROM client_tool_progress p JOIN run_checkpoints c ON c.run_id=p.run_id
                  WHERE p.run_id=$run AND p.proposal_id=$proposal
                    AND json_extract(c.checkpoint_json,'$.pendingProposalId')=$proposal
                    AND (julianday(json_extract(c.checkpoint_json,'$.pendingDetachAt'))<=julianday($now)
                      OR json_extract(c.checkpoint_json,'$.pendingDetachAt') IS NULL
                        AND EXISTS (SELECT 1 FROM client_tool_proposals proposal
                            WHERE proposal.proposal_id=$proposal AND proposal.name=$command)
                        AND json_extract(p.progress_json,'$.elapsedMilliseconds')>=$firstCheck
                        AND (COALESCE(json_extract(c.checkpoint_json,'$.commandMonitoring.proposalId'),'')<>$proposal
                          OR json_extract(c.checkpoint_json,'$.commandMonitoring.lastAttemptAt') IS NULL
                          OR p.revision>COALESCE(json_extract(c.checkpoint_json,'$.commandMonitoring.lastProgressRevision'),0)
                            AND (julianday($now)-julianday(json_extract(c.checkpoint_json,'$.commandMonitoring.lastAttemptAt')))*86400>=$interval)));
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$command", ClientToolNames.CodingCommand);
        command.Parameters.AddWithValue("$firstCheck", CommandMonitoringPolicy.FirstCheckMilliseconds);
        command.Parameters.AddWithValue("$interval", CommandMonitoringPolicy.CheckInterval.TotalSeconds);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static void ValidateCommandProgress(ClientToolProgress progress)
    {
        if (string.IsNullOrWhiteSpace(progress.ProposalId) || progress.ProposalId.Length > 200
            || progress.Revision <= 0 || progress.ElapsedMilliseconds < 0
            || progress.Stdout is null || progress.Stderr is null
            || progress.Stdout.Length > MaximumCommandProgressCharacters || progress.Stderr.Length > MaximumCommandProgressCharacters
            || progress.ProcessId is <= 0 || progress.CpuMilliseconds is { } cpu && (!double.IsFinite(cpu) || cpu < 0)
            || progress.WorkingSetBytes is < 0 || progress.LastOutputElapsedMilliseconds is < 0 || progress.OutputCharacters is < 0
            || progress.LastOutputElapsedMilliseconds > progress.ElapsedMilliseconds)
            throw new ArgumentException("Ungültige oder zu große Prozessfortschrittsdaten.");
    }

    /// <summary>Every unfinished own process tool of an active run, pending or detached into the background.</summary>
    private static async Task<bool> IsOpenOwnedProcessAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runId, string proposalId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM client_tool_proposals p JOIN runs r ON r.run_id=p.run_id
            WHERE p.run_id=$run AND p.proposal_id=$proposal AND p.name IN (
            """ + BackgroundProcessPolicy.SqlDetachableTools + """
            )
              AND r.state IN ('Queued','Running','WaitingForClient') AND p.expires_at>$now
              AND NOT EXISTS(SELECT 1 FROM client_tool_results result WHERE result.proposal_id=p.proposal_id);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<bool> IsTerminalRunProcessAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runId, string proposalId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM client_tool_proposals p JOIN runs r ON r.run_id=p.run_id
            WHERE p.run_id=$run AND p.proposal_id=$proposal AND p.name IN (
            """ + BackgroundProcessPolicy.SqlDetachableTools + """
            )
              AND r.state IN ('Completed','Failed','Cancelled')
              AND NOT EXISTS(SELECT 1 FROM client_tool_results result WHERE result.proposal_id=p.proposal_id);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<ClientToolProgressResponse> ReadCommandStopAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runId, string proposalId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT stop_requested,stop_reason FROM client_tool_progress WHERE run_id=$run AND proposal_id=$proposal;";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new(reader.GetInt64(0) != 0, reader.IsDBNull(1) ? null : reader.GetString(1)) : new(false);
    }

    /// <summary>
    /// Safety net for <see cref="ClientProcessLimits"/>: a process whose own executor did not end it
    /// (older clients, tools without an internal deadline) is stopped through the normal stop receipt
    /// once its reported runtime exceeds its limit plus a short grace period. Images have their own limit per image;
    /// their runtime here also counts the wait for earlier images.
    /// </summary>
    private static async Task<bool> ApplyRuntimeLimitStopAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runId, ClientToolProgress progress, CancellationToken cancellationToken)
    {
        long requested;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT CASE WHEN name=$image THEN -1 ELSE json_extract(proposal_json,'$.arguments.timeoutSeconds') END FROM client_tool_proposals WHERE run_id=$run AND proposal_id=$proposal;";
            read.Parameters.AddWithValue("$image", ImageJobService.ToolName);
            read.Parameters.AddWithValue("$run", runId);
            read.Parameters.AddWithValue("$proposal", progress.ProposalId);
            requested = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
            {
                long value => value,
                double value when double.IsFinite(value) => (long)Math.Min(value, long.MaxValue),
                _ => 0,
            };
        }
        if (requested == -1) return false;
        var limit = BackgroundProcessPolicy.RuntimeLimit(requested);
        if (progress.ElapsedMilliseconds <= (limit + BackgroundProcessPolicy.RuntimeLimitGrace).TotalMilliseconds) return false;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE client_tool_progress SET stop_requested=1, stop_reason=$reason
            WHERE run_id=$run AND proposal_id=$proposal AND stop_requested=0;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", progress.ProposalId);
        command.Parameters.AddWithValue("$reason", BackgroundProcessPolicy.RuntimeLimitReason(limit));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static async Task<bool> ApplyPendingHumanSteeringStopAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runId, string proposalId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE client_tool_progress SET stop_requested=1,
                stop_reason='Der Nutzer hat den laufenden Auftrag umgelenkt. Der aktuelle Befehl wird kontrolliert beendet, damit die neue Anweisung angewendet werden kann.'
            WHERE run_id=$run AND proposal_id=$proposal AND stop_requested=0
              AND EXISTS(SELECT 1 FROM runs WHERE run_id=$run AND state IN ('Queued','Running','WaitingForClient'))
              AND EXISTS(SELECT 1 FROM client_tool_proposals p
                  WHERE p.run_id=$run AND p.proposal_id=$proposal AND p.name IN (
            """ + BackgroundProcessPolicy.SqlDetachableTools + """
            ))
              AND EXISTS(SELECT 1 FROM run_checkpoints c WHERE c.run_id=$run
                  AND json_extract(c.checkpoint_json,'$.pendingProposalId')=$proposal)
              AND NOT EXISTS(SELECT 1 FROM client_tool_results result
                  WHERE result.run_id=$run AND result.proposal_id=$proposal)
              AND EXISTS(
                  SELECT 1 FROM run_steering_inputs input
                  JOIN run_events event ON event.run_id=input.run_id
                    AND event.event_type='run.steering.accepted'
                    AND json_extract(event.data_json,'$.inputId')=input.input_id
                  WHERE input.run_id=$run AND input.applied_at IS NULL
                    AND json_extract(event.data_json,'$.agentProfile') IS NULL);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}
