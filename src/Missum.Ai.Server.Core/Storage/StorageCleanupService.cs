using System.Text.Json;
using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Missum.Ai.Server.Core.Storage;

public sealed class StorageCleanupService : BackgroundService
{
    private const string ExpiredPlaybackArtifact = """
        artifact.expires_at <= $now AND CASE WHEN json_valid(artifact.metadata_json)
            THEN json_extract(artifact.metadata_json,'$.purpose') = 'speech-playback'
                AND lower(CAST(json_extract(artifact.metadata_json,'$.transient') AS TEXT)) IN ('true','1')
            ELSE 0 END
        """;
    // Every upload the stored conversations mention, found in one pass over their runs.
    private const string UploadsOfRuns = """
        SELECT item.value FROM runs run, json_tree(run.request_json) item
        WHERE run.rowid > $after AND item.type = 'text' AND (item.key = 'uploadId' OR item.path = '$.uploadIds')
        """;
    private const string UploadsOfLaterMessages = """
        SELECT item.value FROM runs run CROSS JOIN run_events event, json_each(event.data_json, '$.uploadIds') item
        WHERE event.run_id = run.run_id AND event.event_type = 'run.steering.accepted'
        """;
    private readonly MissumAiDatabase _database;
    private readonly MissumAiServerOptions _options;

    public StorageCleanupService(MissumAiDatabase database, IOptions<MissumAiServerOptions> options)
    {
        _database = database;
        _options = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            await CleanupExpiredAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public async Task CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        var current = DateTimeOffset.UtcNow;
        var now = MissumAiDatabase.FormatTimestamp(current);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Going through all runs takes minutes on a slow drive. No run can save anything while a write transaction is open,
        // and it fails when that lasts too long. So the search comes first and the transaction only deletes.
        var lastRun = 0L;
        await using (var last = connection.CreateCommand())
        {
            last.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM runs;";
            lastRun = (long)(await last.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        var uploads = await ReadIdsAsync(connection, null, "SELECT upload_id FROM uploads WHERE expires_at <= $now",
            "$now", now, cancellationToken).ConfigureAwait(false);
        if (uploads.Count > 0)
            uploads.ExceptWith(await ReadIdsAsync(connection, null, UploadsOfRuns + " UNION " + UploadsOfLaterMessages,
                "$after", 0L, cancellationToken).ConfigureAwait(false));
        var artifacts = await ReadIdsAsync(connection, null, $"SELECT artifact_id FROM artifacts artifact WHERE {ExpiredPlaybackArtifact}",
            "$now", now, cancellationToken).ConfigureAwait(false);

        using var maintenance = await _database.EnterMaintenanceAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // A run that came in since the search may use an expired upload that is still there.
        if (uploads.Count > 0)
            uploads.ExceptWith(await ReadIdsAsync(connection, transaction, UploadsOfRuns, "$after", lastRun, cancellationToken).ConfigureAwait(false));
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            // Runs, journals, checkpoints, heads and tool receipts are durable
            // conversation data. Only explicit conversation deletion may remove
            // them; an elapsed upload/lease lifetime is not a retention policy.
            // Artifacts may be historical evidence, including references in old
            // checkpoints/events. Retain them conservatively rather than scan
            // growing journals at startup to infer whether deletion is safe.
            // Only explicitly marked playback paragraphs are disposable.
            delete.CommandText = """
                DELETE FROM uploads WHERE upload_id IN (SELECT value FROM json_each($uploads));
                DELETE FROM artifacts WHERE artifact_id IN (SELECT value FROM json_each($artifacts));
                DELETE FROM gpu_leases
                WHERE created_at <= $leaseCutoff
                  AND state IN ('released', 'cancelled', 'interrupted');
                """;
            delete.Parameters.AddWithValue("$uploads", JsonSerializer.Serialize(uploads));
            delete.Parameters.AddWithValue("$artifacts", JsonSerializer.Serialize(artifacts));
            delete.Parameters.AddWithValue("$leaseCutoff", MissumAiDatabase.FormatTimestamp(current.AddHours(-24)));
            _ = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        foreach (var id in uploads.Concat(artifacts))
        {
            if (id.StartsWith("upload-", StringComparison.Ordinal))
            {
                var directory = Path.Combine(_options.UploadDirectory, id);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            else if (id.StartsWith("artifact-", StringComparison.Ordinal))
            {
                var path = Path.Combine(_options.ArtifactDirectory, id + ".bin");
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    private static async Task<HashSet<string>> ReadIdsAsync(SqliteConnection connection, SqliteTransaction? transaction, string query,
        string parameter, object value, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = query + ";";
        command.Parameters.AddWithValue(parameter, value);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(reader.GetString(0));
        return result;
    }
}
