using System.Diagnostics;
using Missum.Ai.Contracts;
using Missum.Core.Coding;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.App.Services;

public sealed class WorkspaceToolService(MissumAiConnectionService connection)
{
    /// <param name="keepProjectUnchanged">Plan mode and subagents without edit access: the project stays read-only, so nothing is saved in it.</param>
    public async Task<object> ExecuteAsync(ToolProposal proposal, string? workspace,
        Func<CodingCommandProgress, Task>? progress, Uri? gatewayOverride = null,
        bool keepProjectUnchanged = false, CancellationToken token = default)
    {
        WorkspaceTools.Validate(proposal.Name, proposal.Arguments);
        var args = proposal.Arguments;
        if (proposal.Name == WorkspaceTools.Open)
        {
            var openRelative = args.GetProperty("path").GetString()!;
            var full = WorkspaceFilePath.Resolve(workspace ?? "", openRelative);
            if (!File.Exists(full)) throw new FileNotFoundException("Die Projektanwendung fehlt.", full);
            var extension = Path.GetExtension(full).ToLowerInvariant();
            ProcessStartInfo start;
            if (extension is ".html" or ".htm" or ".pdf")
            {
                var browser = FindBrowser() ?? throw new FileNotFoundException("Chrome oder Edge ist für die Projektvorschau erforderlich.");
                start = new(browser) { UseShellExecute = true, WorkingDirectory = workspace! };
                start.ArgumentList.Add("--app=" + new Uri(full).AbsoluteUri);
                start.ArgumentList.Add("--user-data-dir=" + Path.Combine(Path.GetTempPath(), "Missum", "AppPreviews", proposal.RunId));
                start.ArgumentList.Add("--no-first-run");
            }
            else if (extension == ".exe")
                start = new(full) { UseShellExecute = true, WorkingDirectory = workspace! };
            else throw new InvalidDataException("workspace.open unterstützt HTML/PDF oder native EXE im ausgewählten Workspace.");
            using var opened = Process.Start(start) ?? throw new IOException("Projektanwendung konnte nicht geöffnet werden.");
            return new { opened = true, path = openRelative, processId = opened.Id,
                instruction = "Anwendungsfenster ist gestartet. Für eine belegte Sichtprüfung media.analyze mit window:<Titel des Fensters> aufrufen." };
        }
        if (proposal.Name == WorkspaceTools.ImageEdit)
            return WorkspaceTools.AttachedImage(args) is { } attached
                ? await EditAttachedImageAsync(args, attached, workspace, gatewayOverride, token).ConfigureAwait(false)
                : EditImage(args, workspace);
        if (proposal.Name == WorkspaceTools.ImageInput)
            return await LoadMediaFilesAsync([.. MediaFiles.Orders(MediaFiles.FromImageInput(args)).Select(static order => order.File)],
                workspace, gatewayOverride, keepProjectUnchanged, token).ConfigureAwait(false);
        throw new InvalidOperationException($"Unbekanntes Workspace-Werkzeug: {proposal.Name}");
    }

    private const int ParallelUploads = 4;

    /// <summary>A picture, video or recording by its path, with its type; a picture from elsewhere is copied into the project.</summary>
    private static (string Path, string MediaType, string? CopiedFrom) ResolveMediaFile(string requested, string? workspace, bool keepProjectUnchanged)
    {
        var path = Path.IsPathFullyQualified(requested) ? Path.GetFullPath(requested) : WorkspaceFilePath.Resolve(workspace ?? "", requested);
        if (!File.Exists(path)) throw new FileNotFoundException("Die Datei gibt es nicht." + SimilarNames(path));
        var mediaType = MediaTypeOf(path)
            ?? throw new InvalidDataException("Kein Bild, Video oder Ton. Möglich sind PNG, JPEG, WebP, GIF, BMP und TIFF, MP4, MOV, WebM, MKV und AVI sowie WAV, MP3, M4A, FLAC, OGG, Opus, AAC und WMA.");
        var (kind, maximum) = MediaFiles.KindOf(mediaType) switch { "video" => ("Das Video", 500L), "audio" => ("Die Tonaufnahme", 100L), _ => ("Das Bild", 25L) };
        if (new FileInfo(path).Length is 0) throw new InvalidDataException("Die Datei ist leer.");
        if (new FileInfo(path).Length > maximum * 1024 * 1024) throw new InvalidDataException($"{kind} überschreitet {maximum} MiB.");
        // Every image the session works with lies in its project: one from elsewhere is copied into assets/images/.
        return !keepProjectUnchanged && MediaFiles.KindOf(mediaType) == "image" && ProjectImageStore.CopyIntoProject(path, workspace) is { } copied
            ? (copied, mediaType, path) : (path, mediaType, null);
    }

    /// <summary>Media files of the same folder whose name is almost the missing one: balloon.mp4 for ballon.mp4, haus.jpg for haus.png.</summary>
    private static string SimilarNames(string missing)
    {
        if (Path.GetDirectoryName(missing) is not { } folder || !Directory.Exists(folder)) return "";
        try
        {
            var name = Path.GetFileName(missing).ToUpperInvariant();
            bool SameStem(string file) => string.Equals(Path.GetFileNameWithoutExtension(file), Path.GetFileNameWithoutExtension(missing), StringComparison.OrdinalIgnoreCase);
            string[] similar = [.. Directory.EnumerateFiles(folder).Select(static file => Path.GetFileName(file)).Where(static file => MediaTypeOf(file) is not null)
                .Select(file => (Name: file, Changes: SameStem(file) ? 0 : Changes(name, file.ToUpperInvariant())))
                .Where(file => file.Changes <= Math.Max(2, name.Length / 5))
                .OrderBy(static file => file.Changes).ThenBy(static file => file.Name, StringComparer.OrdinalIgnoreCase).Take(3).Select(static file => file.Name)];
            return similar.Length == 0 ? "" : " Ähnlich heißt in diesem Ordner: " + string.Join(", ", similar) + ".";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ""; }
    }

    // Characters to insert, remove or replace until one name is the other.
    private static int Changes(string left, string right)
    {
        var row = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var i = 1; i <= left.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= right.Length; j++)
                (diagonal, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (left[i - 1] == right[j - 1] ? 0 : 1)));
        }
        return row[^1];
    }

    internal static string? MediaTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
        ".bmp" => "image/bmp", ".tif" or ".tiff" => "image/tiff",
        ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", ".avi" => "video/x-msvideo",
        ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".flac" => "audio/flac", ".ogg" or ".oga" or ".opus" => "audio/ogg",
        ".aac" => "audio/aac", ".wma" => "audio/x-ms-wma",
        _ => null,
    };

    /// <summary>
    /// The window a title means: the one with this id or exact title, otherwise the only one whose title contains it. When
    /// none or several fit, the message names the open windows.
    /// </summary>
    internal static DesktopCaptureTarget FindWindow(IEnumerable<DesktopCaptureTarget> targets, string title)
    {
        var windows = targets.Where(static target => target.Kind == DesktopCaptureTargetKind.Window).ToArray();
        title = title.Trim().Trim('"', '„', '“', '”');
        DesktopCaptureTarget[] fitting = [];
        if (title.Length > 0)
            foreach (var fits in new Func<DesktopCaptureTarget, bool>[]
            {
                target => string.Equals(target.Id, title, StringComparison.OrdinalIgnoreCase),
                target => string.Equals(target.Title, title, StringComparison.OrdinalIgnoreCase),
                target => target.Title.Contains(title, StringComparison.OrdinalIgnoreCase),
            })
                if ((fitting = [.. windows.Where(fits)]).Length > 0) break;
        if (fitting.Length == 1) return fitting[0];
        if (windows.Length == 0) throw new InvalidOperationException("Es ist kein Programmfenster offen. Minimierte Fenster lassen sich nicht aufnehmen.");
        var list = string.Join(", ", (fitting.Length > 0 ? fitting : windows).Take(50).Select(static target => $"„{target.Title}“ ({target.Id})"));
        throw new InvalidOperationException(fitting.Length > 0
            ? $"Mehrere Fenster passen; nenne den genauen Titel oder die Kennung: {list}."
            : (title.Length == 0 ? "Offene Fenster: " : "Kein offenes Fenster passt; minimierte lassen sich nicht aufnehmen. Offen sind: ") + list + ".");
    }

    /// <summary>A capture is kept in the project like every other picture of the session; without one it is only uploaded.</summary>
    private static async Task<MediaToLoad> CaptureWindowAsync(string requested, string title, string? workspace, bool keepProjectUnchanged, CancellationToken token)
    {
        var capture = new DesktopScreenshotService(NullLogger<DesktopScreenshotService>.Instance);
        var target = FindWindow(capture.ListTargets(), title);
        var screenshot = await capture.CaptureAsync(target, token).ConfigureAwait(false);
        var kept = keepProjectUnchanged ? null : ProjectImageStore.CaptureTarget(workspace, target.Title, DateTimeOffset.UtcNow);
        var path = kept ?? Path.Combine(Directory.CreateTempSubdirectory("missum-window-").FullName, ImageSettings.FileSlug(null, target.Title) + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, screenshot.Content, token).ConfigureAwait(false);
        return new(requested, path, screenshot.ContentType, Temporary: kept is null);
    }

    /// <param name="Requested">As the gateway asked for it.</param>
    /// <param name="CopiedFrom">Where a picture from outside the project lies.</param>
    /// <param name="Temporary">In a folder of its own that is deleted after the upload.</param>
    private sealed record MediaToLoad(string Requested, string Path = "", string MediaType = "", string? CopiedFrom = null,
        bool Temporary = false, string? Error = null);

    /// <summary>
    /// Loads the files a step of the gateway names by their path and captures the windows it names, several at the same time.
    /// One that cannot be loaded says why and never stops the others.
    /// </summary>
    private async Task<object> LoadMediaFilesAsync(string[] names, string? workspace, Uri? gatewayOverride, bool keepProjectUnchanged, CancellationToken token)
    {
        // One after another: two pictures of the same name from elsewhere get different names in the project.
        var files = new List<MediaToLoad>();
        foreach (var requested in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (MediaFiles.WindowOf(requested) is { } title)
                {
                    files.Add(await CaptureWindowAsync(requested, title, workspace, keepProjectUnchanged, token).ConfigureAwait(false));
                    continue;
                }
                var (path, mediaType, copiedFrom) = ResolveMediaFile(requested, workspace, keepProjectUnchanged);
                files.Add(new(requested, path, mediaType, copiedFrom));
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                files.Add(new(requested, Error: exception.Message));
            }
        }
        using var client = files.All(static file => file.Error is not null) ? null : gatewayOverride is null
            ? await connection.CreateClientAsync(token).ConfigureAwait(false)
            : await connection.CreateClientAsync(gatewayOverride, ensureProfileNativeRuntime: false, token).ConfigureAwait(false);
        using var slots = new SemaphoreSlim(ParallelUploads);
        try
        {
            return new { source = MediaFiles.LoadOperation, files = await Task.WhenAll(files.Select(LoadAsync)).ConfigureAwait(false) };
        }
        finally
        {
            foreach (var file in files.Where(static file => file.Temporary)) Directory.Delete(Path.GetDirectoryName(file.Path)!, recursive: true);
        }

        async Task<object> LoadAsync(MediaToLoad file)
        {
            if (file.Error is not null) return new { path = file.Requested, error = file.Error };
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var upload = await client!.UploadFileAsync(file.Path, file.MediaType, cancellationToken: token).ConfigureAwait(false);
                var source = ImageSourceIdentity(file.Path, workspace, file.Temporary);
                return new { path = file.Requested, uploadId = upload.UploadId, mediaType = file.MediaType, sha256 = upload.Sha256, length = upload.Length,
                    sourcePath = source.SourcePath,
                    projectPath = source.FromWorkspace ? Path.GetRelativePath(source.WorkspaceRoot!, file.Path).Replace('\\', '/') : null,
                    copiedFrom = file.CopiedFrom };
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                return new { path = file.Requested, error = exception.Message };
            }
            finally { slots.Release(); }
        }
    }

    /// <summary>An image attached to the chat is no project file: its original comes from the gateway.</summary>
    private async Task<object> EditAttachedImageAsync(System.Text.Json.JsonElement args, string uploadId, string? workspace,
        Uri? gatewayOverride, CancellationToken token)
    {
        using var client = gatewayOverride is null
            ? await connection.CreateClientAsync(token).ConfigureAwait(false)
            : await connection.CreateClientAsync(gatewayOverride, ensureProfileNativeRuntime: false, token).ConfigureAwait(false);
        var original = await client.ExportOriginalUploadAsync(uploadId, token).ConfigureAwait(false);
        var file = Path.Combine(Path.GetTempPath(), "missum-edit-" + Guid.NewGuid().ToString("N"));
        try
        {
            await client.DownloadArtifactAsync(original.ArtifactId, file, cancellationToken: token).ConfigureAwait(false);
            return EditImage(args, workspace, file);
        }
        finally { File.Delete(file); }
    }

    /// <summary>
    /// "Bild erstellen" for an existing image: applies the chosen settings and writes a new version under
    /// assets/images/ (never over the original or another file). <paramref name="attachment"/> is the downloaded
    /// original of an attached image; otherwise the call names a project file.
    /// </summary>
    internal static object EditImage(System.Text.Json.JsonElement args, string? workspace, string? attachment = null)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            throw new InvalidOperationException("image.edit braucht einen Projektordner.");
        var relative = attachment is null ? args.GetProperty("path").GetString()!.Replace('\\', '/').TrimStart('/') : null;
        var source = attachment ?? WorkspaceFilePath.Resolve(workspace, relative!);
        if (!File.Exists(source))
            throw new FileNotFoundException("Das Bild fehlt im Projekt. Ein an den Chat angehängtes Bild nennst du mit uploadId statt path.", relative);
        if (new FileInfo(source).Length > 64L * 1024 * 1024) throw new InvalidDataException("Das Bild überschreitet 64 MiB.");
        var settings = ImageSettings.FromArguments(args);
        var name = args.TryGetProperty("name", out var named) && named.GetString() is { Length: > 0 } text ? text : null;
        var targetRelative = EditedImagePath(attachment is null ? Path.GetFileNameWithoutExtension(source) : "bild", name, settings);
        var target = ProjectImageStore.Target(workspace, targetRelative)
            ?? throw new InvalidDataException("Der Zielpfad für das bearbeitete Bild ist ungültig.");
        var (width, height) = ImageSettingsProcessor.Apply(source, target, settings);
        var saved = Path.GetRelativePath(workspace, target).Replace('\\', '/');
        return new
        {
            success = true, path = saved, source = attachment is null ? Path.GetRelativePath(workspace, source).Replace('\\', '/') : "Anhang",
            width, height, settings = settings.Describe(),
            instruction = "Neue Fassung gespeichert, das Original ist unverändert. Binde genau diesen Pfad im Element ein und prüfe die Seite.",
        };
    }

    private static readonly System.Text.RegularExpressions.Regex GeneratedSuffix = new(@"(-\d{6,8}){1,2}(-\d{1,2})?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>assets/images/&lt;name&gt;-&lt;settings&gt;.png, e.g. hafen-16x9-2048-2x-sepia.png.</summary>
    internal static string EditedImagePath(string sourceName, string? name, ImageSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var baseName = ImageSettings.FileSlug(name ?? GeneratedSuffix.Replace(sourceName, ""), sourceName);
        var tag = string.Join('-', new[]
        {
            settings.Format?.Replace(':', 'x'),
            settings.Resolution?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            settings.Upscale is { } upscale ? upscale.ToString(System.Globalization.CultureInfo.InvariantCulture) + "x" : null,
            settings.Filter,
        }.Where(static part => part is not null));
        return $"{ProjectImageStore.Folder}/{baseName}{(tag.Length > 0 ? "-" + tag : "")}.png";
    }

    internal static (string? SourcePath, string? WorkspaceRoot, bool FromWorkspace) ImageSourceIdentity(
        string path, string? workspace, bool temporary)
    {
        if (temporary) return (null, null, false); // A window capture is not a generated project plot.
        var fullPath = Path.GetFullPath(path);
        if (string.IsNullOrWhiteSpace(workspace) || !Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace))
            return (fullPath, null, false);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return (fullPath, root, false);
        // Reuse the existing project-path checks, including junction rejection.
        _ = WorkspaceFilePath.Resolve(root, Path.GetRelativePath(root, fullPath));
        return (fullPath, root, true);
    }
    private static string? FindBrowser()
    {
        foreach (var directory in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
            foreach (var relative in new[] { "Google/Chrome/Application/chrome.exe", "Microsoft/Edge/Application/msedge.exe" })
            {
                var path = Path.Combine(directory, relative);
                if (File.Exists(path)) return path;
            }
        return null;
    }
}
