namespace Missum.App.Services;

/// <summary>
/// The Lean harness writes an audit copy of every checked source (work/lean/.missum/audit/MissumAudit&lt;hash&gt;.lean)
/// and every draft (…/drafts/Proof&lt;hash&gt;.lean). Each check reads only its own files and recreates them when
/// missing; the receipts keep the checked source text. Without pruning they pile up (628 audits and 172 drafts in a
/// long Science project) and every check measures them all, up to the 4,096-file and 512-KiB limits of a run.
/// Before a check, files older than <see cref="KeepAge"/> beyond the newest <see cref="KeepNewest"/> are removed.
/// </summary>
internal static class LeanWorkArtifacts
{
    internal const int KeepNewest = 128;
    internal static readonly TimeSpan KeepAge = TimeSpan.FromHours(6);

    public static int Prune(string workPath, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var removed = 0;
        foreach (var name in new[] { "audit", "drafts" })
        {
            var directory = Path.Combine(workPath, "lean", ".missum", name);
            if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null) continue;
            var files = new DirectoryInfo(directory).EnumerateFiles("*.lean", SearchOption.TopDirectoryOnly)
                .Where(static file => file.LinkTarget is null)
                .OrderByDescending(static file => file.LastWriteTimeUtc)
                .Skip(KeepNewest)
                .Where(file => now - file.LastWriteTimeUtc > KeepAge);
            foreach (var file in files)
            {
                try
                {
                    file.Delete();
                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A file in use stays; the next check tries again.
                }
            }
        }
        return removed;
    }
}
