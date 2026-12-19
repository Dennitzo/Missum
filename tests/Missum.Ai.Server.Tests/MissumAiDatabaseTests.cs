using Missum.Ai.Server.Core.Data;

namespace Missum.Ai.Server.Tests;

public sealed class MissumAiDatabaseTests
{
    [Fact]
    public async Task InitializationAppliesVersionedSchemaInWalMode()
    {
        using var context = new TestServerContext();
        await using var connection = await context.Database.OpenConnectionAsync();

        await using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(7L, Convert.ToInt64(await version.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        await using var migration = connection.CreateCommand();
        migration.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE version IN (1, 2, 3, 4, 5, 6, 7);";
        Assert.Equal(7L, Convert.ToInt64(await migration.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        await using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", Convert.ToString(await journal.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture), ignoreCase: true);
    }

    [Fact]
    public async Task VersionSixRemovesTheRunsOfTheRemovedCompanyMode()
    {
        using var context = new TestServerContext();
        await using (var connection = await context.Database.OpenConnectionAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO runs(run_id,idempotency_key,state,mode,request_json,created_at,updated_at) VALUES
                    ('company','key-company','completed','coding','{"sessionId":"79c23bae-0d81-453b-8862-761f70daeb38","clientCapabilities":["coding","Company"]}','2026-12-01T00:00:00Z','2026-12-01T00:00:00Z'),
                    ('project','key-project','completed','coding','{"sessionId":"64fa916e-9454-4625-9970-0ac80604dd0e","clientCapabilities":["coding"]}','2026-12-01T00:00:00Z','2026-12-01T00:00:00Z'),
                    ('codex','key-codex','completed','coding','{"sessionId":"11111111-1111-1111-1111-111111111111","clientCapabilities":["coding","coding.process"]}','2026-12-01T00:00:00Z','2026-12-01T00:00:00Z');
                INSERT INTO run_events(run_id,event_type,data_json,created_at) VALUES
                    ('company','run.completed','{}','2026-12-01T00:00:00Z'),('codex','run.completed','{}','2026-12-01T00:00:00Z');
                INSERT INTO run_cancel_keys(idempotency_key,session_id,cancelled_at) VALUES
                    ('key-company','79c23bae-0d81-453b-8862-761f70daeb38','2026-12-01T00:00:00Z'),
                    ('key-codex','11111111-1111-1111-1111-111111111111','2026-12-01T00:00:00Z');
                DELETE FROM schema_migrations WHERE version IN (6, 7);
                PRAGMA user_version=5;
                """;
            await command.ExecuteNonQueryAsync();
        }
        using var upgraded = new MissumAiDatabase(context.WrappedOptions);
        await using (var connection = await upgraded.OpenConnectionAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT group_concat(run_id) FROM runs;";
            Assert.Equal("codex", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT group_concat(run_id) FROM run_events;";
            Assert.Equal("codex", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT group_concat(idempotency_key) FROM run_cancel_keys;";
            Assert.Equal("key-codex", await command.ExecuteScalarAsync());
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(7L, (long)(await command.ExecuteScalarAsync())!);
            // Version 7: the table for runs paused for a prompt of another session.
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'run_pauses';";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        }
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(context.Options.DatabasePath)!, "*.pre-v6-*.bak"));
        // A later start finds nothing more to remove and takes no further backup.
        using var again = new MissumAiDatabase(context.WrappedOptions);
        await again.InitializeAsync();
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(context.Options.DatabasePath)!, "*.pre-v6-*.bak"));
    }
}
