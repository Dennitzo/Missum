namespace Missum.Core.Coding;

/// <summary>
/// What the change overview of a run leaves out because it is binary bulk nobody reads as a difference and copying
/// it for every run costs minutes and gigabytes: the packed assets and build folders of an Unreal project, and
/// single files beyond <see cref="LargeFileBytes"/>. Text beside them (configuration, source, notes) stays in.
/// The files themselves are never touched; they are only not copied into the private comparison repository.
/// </summary>
public sealed class CodingBinaryAssetFilter
{
    public const long LargeFileBytes = 100L * 1024 * 1024;
    private const int MaximumListedFiles = 5000;
    private const int MaximumVisitedDirectories = 200_000;
    // Unreal's packed formats: assets, maps and their bulk data, cooked containers.
    private static readonly string[] AssetExtensions = [".uasset", ".umap", ".ubulk", ".uexp", ".uptnl", ".pak", ".utoc", ".ucas"];
    // Rebuilt by the editor from the project; a project of any size carries gigabytes of them.
    private static readonly string[] UnrealBuildFolders = ["Intermediate", "DerivedDataCache", "Saved", "Binaries"];
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly string[] _paths;

    private CodingBinaryAssetFilter(string[] paths) => _paths = paths;
    public static CodingBinaryAssetFilter Empty { get; } = new([]);

    /// <summary>Folders and single files left out, relative to the workspace with forward slashes.</summary>
    public IReadOnlyList<string> ExcludedPaths => _paths;

    /// <summary>Pathspecs that leave the packed asset formats out of a "git add" (<paramref name="exclude"/>) or name them for a removal.</summary>
    public static IEnumerable<string> AssetPathspecs(bool exclude) =>
        AssetExtensions.Select(extension => (exclude ? ":(top,exclude,glob,icase)**/*" : ":(top,glob,icase)**/*") + extension);

    public static bool IsAsset(string path) =>
        AssetExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    public bool IsExcluded(string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        return IsAsset(path) || _paths.Any(excluded => string.Equals(path, excluded, Comparison) || path.StartsWith(excluded + "/", Comparison));
    }

    public static CodingBinaryAssetFilter Discover(string workspace, CancellationToken cancellationToken = default)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var excluded = new List<string>();
        var files = 0;
        var visited = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory) && visited++ < MaximumVisitedDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var unreal = false;
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    if (file.Extension.Equals(".uproject", StringComparison.OrdinalIgnoreCase)) unreal = true;
                    // The size comes with the directory listing: no file is opened for it.
                    else if (files < MaximumListedFiles && file.Length > LargeFileBytes && !IsAsset(file.Name)
                        && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        excluded.Add(Relative(root, file.FullName));
                        files++;
                    }
                }
                foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
                {
                    if (child.Name is ".git" or "node_modules" || child.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (unreal && UnrealBuildFolders.Contains(child.Name, StringComparer.OrdinalIgnoreCase)) excluded.Add(Relative(root, child.FullName));
                    else pending.Push(child.FullName);
                }
            }
            // A folder that cannot be listed is left to Git, which reports it or skips it by the user's rules.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        excluded.Sort(StringComparer.Ordinal);
        return new([.. excluded]);
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
