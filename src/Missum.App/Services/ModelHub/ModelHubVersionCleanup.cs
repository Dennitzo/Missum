using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Missum.Core.Models;

namespace Missum.App.Services.ModelHub;

/// <summary>What replacing the older copies of a quantization did.</summary>
/// <param name="FreedBytes">Disk space given back (hard links that the new version still uses count nothing).</param>
/// <param name="Removed">Deleted files.</param>
/// <param name="InUse">Files that could not be deleted yet, usually because the model is loaded.</param>
/// <param name="OldCatalogIds">Gateway ids of the replaced versions.</param>
public sealed record ModelVersionCleanup(long FreedBytes, IReadOnlyList<string> Removed, IReadOnlyList<string> InUse, IReadOnlyList<string> OldCatalogIds)
{
    public static ModelVersionCleanup None { get; } = new(0, [], [], []);
}

/// <summary>
/// An update replaces the old version instead of keeping it: once the new snapshot of a quantization is
/// complete, its copies in the other snapshots of the same repository and download folder are deleted.
/// A copy is the quantization with the same label, or the same model file paths (also an incomplete
/// split copy). Vision projector, draft head and the encoder and decoders of a video model are shared by
/// every quantization of a snapshot and go only with its last model. An emptied snapshot is removed; blobs that huggingface_hub linked into it
/// are deleted once no snapshot links to them any more. A file in use (a model the runtime has loaded)
/// is reported and deleted later.
/// </summary>
public static class ModelHubVersionCleanup
{
    public static ModelVersionCleanup RemoveOlderCopies(
        string downloadFolder,
        string repo,
        string keepCommit,
        string label,
        IEnumerable<string> repoPaths,
        IReadOnlySet<string>? keep = null)
    {
        var repository = ModelHubCatalogId.RepositoryFolder(downloadFolder, repo);
        var snapshots = Path.Combine(repository, "snapshots");
        if (!Directory.Exists(snapshots)) return ModelVersionCleanup.None;
        var parts = new HashSet<string>(repoPaths.Where(path => !IsCompanion(repo, path)), StringComparer.OrdinalIgnoreCase);
        long freed = 0;
        List<string> removed = [], inUse = [], ids = [];
        var blobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in Directory.EnumerateDirectories(snapshots).ToList())
        {
            var commit = Path.GetFileName(snapshot);
            if (string.Equals(commit, keepCommit, StringComparison.OrdinalIgnoreCase)) continue;
            var local = Models(repo, snapshot);
            var matched = ModelHubQuantizations.Group(local)
                .Where(group => string.Equals(group.Label, label, StringComparison.OrdinalIgnoreCase) || group.Parts.Any(part => parts.Contains(part.Path)))
                .ToList();
            var doomed = new HashSet<string>(matched.SelectMany(group => group.Parts).Select(part => part.Path), StringComparer.OrdinalIgnoreCase);
            // An incomplete split copy forms no group; its parts still belong to this quantization.
            doomed.UnionWith(local.Select(file => file.Path).Where(parts.Contains));
            if (doomed.Count == 0) continue;
            ids.AddRange(matched.Select(group => ModelHubCatalogId.For(repo, commit, group.Primary.Path)));
            if (!local.Any(file => !IsCompanion(repo, file.Path) && !doomed.Contains(file.Path)))
                doomed.UnionWith(local.Select(file => file.Path).Where(path => IsCompanion(repo, path)));
            foreach (var path in doomed)
            {
                var full = Path.Combine(snapshot, path.Replace('/', Path.DirectorySeparatorChar));
                // A queued update still links this file into its new snapshot.
                if (keep?.Contains(full) == true) continue;
                if (TryDelete(full, repository, blobs) is { } bytes) { freed += bytes; removed.Add(full); }
                else inUse.Add(full);
            }
            RemoveIfEmpty(repo, snapshot);
        }
        freed += RemoveUnreferencedBlobs(repository, blobs);
        return new(freed, removed, inUse, ids);
    }

    /// <summary>Tries the files that were in use again; returns the bytes freed and the files still in use.</summary>
    public static (long FreedBytes, IReadOnlyList<string> InUse) RetryRemoval(IEnumerable<string> paths)
    {
        long freed = 0;
        var inUse = new List<string>();
        foreach (var byRepository in paths.GroupBy(RepositoryOf, StringComparer.OrdinalIgnoreCase))
        {
            // Only files inside a snapshot folder are ever deleted.
            if (byRepository.Key.Length == 0) continue;
            var blobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in byRepository)
            {
                if (TryDelete(path, byRepository.Key, blobs) is { } bytes) freed += bytes;
                else inUse.Add(path);
            }
            var repo = Path.GetFileName(byRepository.Key)["models--".Length..].Replace("--", "/", StringComparison.Ordinal);
            foreach (var snapshot in byRepository.Select(SnapshotOf).Distinct(StringComparer.OrdinalIgnoreCase)) RemoveIfEmpty(repo, snapshot);
            freed += RemoveUnreferencedBlobs(byRepository.Key, blobs);
        }
        return (freed, inUse);
    }

    /// <summary>Points settings that named a replaced version at the new one: selection, context limit, reasoning effort.</summary>
    public static AppSettings MoveModelSettings(AppSettings settings, IReadOnlyCollection<string> oldIds, string newId)
    {
        bool Old(string? id) => id is not null && oldIds.Contains(id, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, T> Move<T>(Dictionary<string, T> source)
        {
            var moved = new Dictionary<string, T>(source, StringComparer.OrdinalIgnoreCase);
            foreach (var id in oldIds)
                if (moved.Remove(id, out var value)) moved.TryAdd(newId, value);
            return moved;
        }
        return settings with
        {
            SelectedModel = Old(settings.SelectedModel) ? newId : settings.SelectedModel,
            SelectedCodingModel = Old(settings.SelectedCodingModel) ? newId : settings.SelectedCodingModel,
            SelectedImageModel = Old(settings.SelectedImageModel) ? newId : settings.SelectedImageModel,
            SelectedVideoModel = Old(settings.SelectedVideoModel) ? newId : settings.SelectedVideoModel,
            ContextLimitsByModel = Move(settings.ContextLimitsByModel),
            ReasoningEffortsByModel = Move(settings.ReasoningEffortsByModel),
        };
    }

    /// <summary>
    /// Vision projector, draft head, imatrix and the encoder and decoders of a video model: files that belong to a
    /// model but are none.
    /// </summary>
    private static bool IsCompanion(string repo, string path) =>
        ModelHubQuantizations.IsProjector(path) || ModelHubQuantizations.IsDraft(path) || ModelHubMediaModels.IsOwnCompanion(repo, path)
        || path[(path.LastIndexOf('/') + 1)..].Contains("imatrix", StringComparison.OrdinalIgnoreCase);

    private static List<HubFile> Models(string repo, string snapshot)
    {
        var files = new List<HubFile>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(snapshot, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(snapshot, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.StartsWith(".download/", StringComparison.Ordinal)
                    || !relative.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !ModelHubMediaModels.IsOwnCompanion(repo, relative)) continue;
                files.Add(new HubFile(relative, new FileInfo(file).Length, null));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { _ = exception; }
        return files;
    }

    /// <summary>Deletes one file: null while it is in use, else the bytes this gave back.</summary>
    private static long? TryDelete(string path, string repository, HashSet<string> blobs)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return 0;
            long bytes = 0;
            if (info.LinkTarget is { } target)
            {
                // huggingface_hub links snapshot files to blobs\<sha256>: the link itself frees nothing.
                var blob = Path.GetFullPath(target, Path.GetDirectoryName(path)!);
                if (blob.StartsWith(Path.Combine(repository, "blobs") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) blobs.Add(blob);
            }
            // An unchanged file the update took over by hard link stays on disk under the new snapshot.
            else if (LinkCount(path) <= 1) bytes = info.Length;
            info.Delete();
            return bytes;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static long RemoveUnreferencedBlobs(string repository, HashSet<string> candidates)
    {
        if (candidates.Count == 0) return 0;
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(repository, "snapshots"), "*", SearchOption.AllDirectories))
                if (new FileInfo(file).LinkTarget is { } target) referenced.Add(Path.GetFullPath(target, Path.GetDirectoryName(file)!));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
        long freed = 0;
        foreach (var blob in candidates.Where(blob => !referenced.Contains(blob)))
        {
            try
            {
                var info = new FileInfo(blob);
                if (!info.Exists) continue;
                var bytes = info.Length;
                info.Delete();
                freed += bytes;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return freed;
    }

    /// <summary>Removes a snapshot that holds no model and no partial download any more.</summary>
    private static void RemoveIfEmpty(string repo, string snapshot)
    {
        try
        {
            if (!Directory.Exists(snapshot)) return;
            if (Models(repo, snapshot).Count > 0
                || Directory.EnumerateFiles(snapshot, "*.part", SearchOption.AllDirectories).Any()) return;
            Directory.Delete(snapshot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>"…\models--unsloth--X\snapshots\&lt;commit&gt;\…" → "…\models--unsloth--X"; empty when the path is no snapshot file.</summary>
    private static string RepositoryOf(string path)
    {
        var snapshot = SnapshotOf(path);
        var snapshots = Path.GetDirectoryName(snapshot);
        return snapshots is not null && string.Equals(Path.GetFileName(snapshots), "snapshots", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(snapshots) ?? "" : "";
    }

    private static string SnapshotOf(string path)
    {
        for (var current = Path.GetDirectoryName(path); current is not null; current = Path.GetDirectoryName(current))
            if (string.Equals(Path.GetFileName(Path.GetDirectoryName(current)), "snapshots", StringComparison.OrdinalIgnoreCase)) return current;
        return "";
    }

    private static int LinkCount(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // FILE_STANDARD_INFO: AllocationSize, EndOfFile, NumberOfLinks (offset 16), DeletePending, Directory.
            var information = new byte[24];
            return GetFileInformationByHandleEx(handle, 1, information, information.Length) ? BitConverter.ToInt32(information, 16) : 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 1; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, [Out] byte[] information, int size);
}
