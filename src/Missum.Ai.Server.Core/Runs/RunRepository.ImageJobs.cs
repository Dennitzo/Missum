using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Data;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunRepository
{
    /// <summary>
    /// Stores an image job under the id of its tool step. The same call can come a second time after a restart; the
    /// job of the first one is then kept. It is never proposed to the client, because the gateway runs it itself.
    /// </summary>
    internal async Task SaveImageJobAsync(string runId, string processId, JsonElement arguments, string summary,
        CancellationToken cancellationToken = default)
    {
        var proposal = new ToolProposal(processId, runId, ImageJobService.ToolName, arguments.Clone(), ToolRiskClass.ReadOnly,
            summary, DateTimeOffset.MaxValue);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO client_tool_proposals(proposal_id, run_id, name, proposal_json, expires_at, created_at)
            VALUES($proposal, $run, $name, $json, $expires, $created)
            ON CONFLICT(proposal_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$proposal", processId);
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$name", proposal.Name);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(proposal, _database.JsonOptions));
        command.Parameters.AddWithValue("$expires", MissumAiDatabase.FormatTimestamp(proposal.ExpiresAt));
        command.Parameters.AddWithValue("$created", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The unfinished image jobs of all active runs in the order they were given.</summary>
    internal async Task<IReadOnlyList<ImageJob>> GetOpenImageJobsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.proposal_json, p.created_at, COALESCE(progress.revision, 0), COALESCE(progress.stop_requested, 0), progress.stop_reason
            FROM client_tool_proposals p
            JOIN runs r ON r.run_id = p.run_id
            LEFT JOIN client_tool_progress progress ON progress.proposal_id = p.proposal_id
            WHERE p.name = $name AND r.state IN ('Queued', 'Running', 'WaitingForClient') AND p.expires_at > $now
              AND NOT EXISTS (SELECT 1 FROM client_tool_results result WHERE result.proposal_id = p.proposal_id)
            ORDER BY p.created_at, p.rowid;
            """;
        command.Parameters.AddWithValue("$name", ImageJobService.ToolName);
        command.Parameters.AddWithValue("$now", MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
        var jobs = new List<ImageJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var proposal = JsonSerializer.Deserialize<ToolProposal>(reader.GetString(0), _database.JsonOptions)!;
            jobs.Add(new(proposal.RunId, proposal.ProposalId, proposal.Arguments, MissumAiDatabase.ParseTimestamp(reader.GetString(1)),
                reader.GetInt64(2), reader.GetInt64(3) != 0, reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return jobs;
    }

    /// <summary>The run a background process belongs to; null for an unknown id.</summary>
    internal async Task<string?> GetProcessRunAsync(string processId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT run_id FROM client_tool_proposals WHERE proposal_id = $proposal AND name IN ("
            + BackgroundProcessPolicy.SqlDetachableTools + ");";
        command.Parameters.AddWithValue("$proposal", processId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
