using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Missum.Ai.Server.Tests;

/// <summary>
/// How long a test waits for something that must happen. It only ends a test that hangs, so it is far above what a
/// loaded build runner needs; it says nothing about how fast the code has to be.
/// </summary>
internal static class HangGuard
{
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);
}

internal sealed class TestServerContext : IDisposable
{
    public TestServerContext()
    {
        Root = Path.Combine(Path.GetTempPath(), "Missum-AI-Server-Tests", Guid.NewGuid().ToString("N"));
        Options = new MissumAiServerOptions
        {
            DataDirectory = Root,
            // Thousands of commits that each wait for the disk stall a build runner for half a minute.
            FlushDatabaseToDisk = false,
        };
        Database = new MissumAiDatabase(Microsoft.Extensions.Options.Options.Create(Options));
    }

    public string Root { get; }

    public MissumAiServerOptions Options { get; }

    public MissumAiDatabase Database { get; }

    public IOptions<MissumAiServerOptions> WrappedOptions => Microsoft.Extensions.Options.Options.Create(Options);

    public void Dispose()
    {
        Database.Dispose();
        // Other test classes use their own databases concurrently. Clearing all
        // pools races their connection checkout/native command lifetime. Release
        // only this fixture's exact pool before removing its private directory.
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString());
        SqliteConnection.ClearPool(pool);
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
