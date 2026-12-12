using Missum.Core.Contracts;
using Missum.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Missum.Tests;

internal sealed class TestEnvironment : IAsyncDisposable
{
    private readonly HashSet<string> _additionalDatabasePaths = [];
    private TestEnvironment(string directory, ServiceProvider services)
    {
        Directory = directory;
        Services = services;
        DatabasePath = services.GetRequiredService<IMissumDatabase>().DatabasePath;
    }

    internal string Directory { get; }
    internal string DatabasePath { get; }
    internal ServiceProvider Services { get; }
    internal T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    internal void TrackDatabase(string databasePath) => _additionalDatabasePaths.Add(databasePath);

    // The files of a database that went through every migration once in this test process. A new environment starts
    // from a copy: running all migrations for each of several thousand tests, dozens at a time, kept the disk so
    // busy that a test of half a second took a minute. The migrations themselves have their own tests, which build
    // their databases by hand.
    private static readonly Lazy<Task<IReadOnlyList<(string Name, byte[] Content)>>> MigratedDatabase = new(BuildMigratedDatabaseAsync);

    internal static async Task<TestEnvironment> CreateAsync()
    {
        var template = await MigratedDatabase.Value.ConfigureAwait(false);
        var environment = Create();
        System.IO.Directory.CreateDirectory(environment.Directory);
        foreach (var (name, content) in template)
            await File.WriteAllBytesAsync(Path.Combine(environment.Directory, name), content).ConfigureAwait(false);
        await environment.Get<IMissumDatabase>().InitializeAsync().ConfigureAwait(false);
        return environment;
    }

    /// <summary>
    /// An environment whose database runs every migration itself. Only for tests about what a first start leaves
    /// (the backups before a migration, the schema of a new database); everything else uses <see cref="CreateAsync"/>.
    /// </summary>
    internal static async Task<TestEnvironment> CreateFreshAsync()
    {
        var environment = Create();
        await environment.Get<IMissumDatabase>().InitializeAsync().ConfigureAwait(false);
        return environment;
    }

    private static TestEnvironment Create()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"Missum-tests-{Guid.NewGuid():N}");
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddMissumInfrastructure(options => options.DataDirectory = directory);
        return new TestEnvironment(directory, collection.BuildServiceProvider(validateScopes: true));
    }

    private static async Task<IReadOnlyList<(string Name, byte[] Content)>> BuildMigratedDatabaseAsync()
    {
        var environment = Create();
        try
        {
            await environment.Get<IMissumDatabase>().InitializeAsync().ConfigureAwait(false);
            await environment.Services.DisposeAsync().ConfigureAwait(false);
            // Closing the last connection writes the log back into the database file.
            TestSqlitePools.ClearDatabasePool(environment.DatabasePath);
            var files = new List<(string, byte[])>();
            foreach (var file in System.IO.Directory.EnumerateFiles(environment.Directory))
                files.Add((Path.GetFileName(file), await File.ReadAllBytesAsync(file).ConfigureAwait(false)));
            if (files.Any(static file => file.Item1.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) && file.Item2.Length > 0))
                throw new InvalidOperationException("The migrated test database still has an open write-ahead log.");
            return files;
        }
        finally { await environment.DisposeAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync().ConfigureAwait(false);
        TestSqlitePools.ClearDatabasePool(DatabasePath);
        try
        {
            var root = Path.GetFullPath(Directory);
            if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetTempPath())
                || !Path.GetFileName(root).StartsWith("Missum-tests-", StringComparison.Ordinal)) throw new IOException("Unexpected test directory.");
            TestSqlitePools.ClearDatabaseBackups(DatabasePath);
            foreach (var databasePath in _additionalDatabasePaths)
            {
                TestSqlitePools.ClearDatabasePool(databasePath);
                TestSqlitePools.ClearDatabaseBackups(databasePath);
            }
            foreach (var file in System.IO.Directory.EnumerateFiles(root, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            System.IO.Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
    }
}
