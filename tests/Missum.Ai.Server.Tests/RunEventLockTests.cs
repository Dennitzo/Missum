using Microsoft.Data.Sqlite;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class RunEventLockTests
{
    private static RunRequest Request() => new(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Baue das Projekt.")])]);

    [Fact]
    public async Task AProgressEventIsSkippedWhileAnotherWriterHoldsTheDatabaseInsteadOfEndingTheAnswer()
    {
        using var context = new TestServerContext();
        context.Options.DatabaseBusyTimeoutMilliseconds = 50;
        var repository = new RunRepository(context.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;

        // Another writer (here: a held write transaction) keeps the database locked longer than every retry.
        await using (var holder = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = context.Options.DatabasePath, Pooling = false }.ToString()))
        {
            await holder.OpenAsync();
            await using (var begin = holder.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                await begin.ExecuteNonQueryAsync();
            }

            var skipped = await repository.TryAppendProgressEventAsync(run, RunEventTypes.ModelGeneration,
                new ModelGenerationEvent("tokenProgress", GeneratedTokens: 90));
            Assert.Null(skipped);
            // Events that carry the answer itself still fail loudly once every retry waited in vain.
            var error = await Assert.ThrowsAsync<SqliteException>(() => repository.AppendEventAsync(run, RunEventTypes.TextDelta, new TextDeltaEvent("Text")));
            Assert.True(RunRepository.IsTransientLock(error));

            await using var rollback = holder.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            await rollback.ExecuteNonQueryAsync();
        }

        // Once the writer is gone, events are written again.
        Assert.NotNull(await repository.TryAppendProgressEventAsync(run, RunEventTypes.ModelGeneration,
            new ModelGenerationEvent("tokenProgress", GeneratedTokens: 91)));
    }

    [Fact]
    public async Task AWriteThatIsLockedOnlyForAMomentIsWrittenAgain()
    {
        using var context = new TestServerContext();
        context.Options.DatabaseBusyTimeoutMilliseconds = 50;
        var repository = new RunRepository(context.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;

        await using var holder = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = context.Options.DatabasePath, Pooling = false }.ToString());
        await holder.OpenAsync();
        await using (var begin = holder.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }
        var append = repository.AppendEventAsync(run, RunEventTypes.TextDelta, new TextDeltaEvent("Antwort"));
        await Task.Delay(300);
        await using (var rollback = holder.CreateCommand())
        {
            rollback.CommandText = "ROLLBACK;";
            await rollback.ExecuteNonQueryAsync();
        }

        var written = await append;
        Assert.Contains(await repository.GetEventsAfterAsync(run, 0), item => item.Id == written.Id);
    }
}
