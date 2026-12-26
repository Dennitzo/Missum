using System.Globalization;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Workers;

/// <summary>A picture or video for the media worker: a file the gateway keeps, or an upload (then without a path).</summary>
public sealed record MediaSource(string Path, bool Video, string? UploadId = null);

/// <summary>A decoded picture in the worker's folder; <see cref="WorkerOrchestrator.DeleteTemporary"/> removes it.</summary>
public sealed record MediaStill(string Path, int Width, int Height);

public sealed partial class WorkerOrchestrator
{
    /// <summary>What the metadata of a generated video tells about it.</summary>
    internal const string VideoSeconds = "durationSeconds", VideoWidth = "width", VideoHeight = "height", VideoSound = "sound",
        VideoSheet = "sheetArtifactId", VideoSheetHash = "sheetSha256", VideoSheetSeconds = "sheetSeconds";

    /// <summary>The folder both the gateway and the media worker write to.</summary>
    internal string SharedVideoFolder => _options.WorkerArtifactDirectory;

    /// <summary>
    /// Stores one MP4 made from the given videos in playing order. Its sheet, a picture with some frames, is kept beside it
    /// for a model that wants to see the video.
    /// </summary>
    public async Task<ArtifactDescriptor> EncodeVideoAsync(IReadOnlyList<MediaSource> sources, int width, int height, bool sound,
        string fileName, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(metadata);
        var copies = new List<string>();
        try
        {
            var paths = new List<string>();
            foreach (var source in sources) paths.Add(await ShareAsync(source, copies, cancellationToken).ConfigureAwait(false));
            var result = await _workers.EncodeVideoAsync(new(paths, width, height, VideoSettings.FramesPerSecond, sound), cancellationToken)
                .ConfigureAwait(false);
            var sheet = await ImportAsync(result.Artifacts.Single(static item => item.Role == "sheet").RelativePath,
                Path.GetFileNameWithoutExtension(fileName) + "-einzelbilder.jpg", "image/jpeg",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["visibility"] = "internal", ["role"] = "sheet" }, cancellationToken).ConfigureAwait(false);
            var facts = result.Metadata;
            return await ImportAsync(result.Artifacts.Single(static item => item.Role == "video").RelativePath, fileName, "video/mp4",
                new Dictionary<string, string>(metadata, StringComparer.Ordinal)
                {
                    [VideoSeconds] = facts.GetProperty("durationSeconds").GetDouble().ToString("0.##", CultureInfo.InvariantCulture),
                    [VideoWidth] = width.ToString(CultureInfo.InvariantCulture),
                    [VideoHeight] = height.ToString(CultureInfo.InvariantCulture),
                    [VideoSound] = facts.GetProperty("sound").GetBoolean() ? "true" : "false",
                    [VideoSheet] = sheet.ArtifactId,
                    [VideoSheetHash] = sheet.Sha256,
                    [VideoSheetSeconds] = string.Join(' ', facts.GetProperty("sheetSeconds").EnumerateArray()
                        .Select(static item => item.GetDouble().ToString("0.0", CultureInfo.InvariantCulture))),
                }, cancellationToken).ConfigureAwait(false);
        }
        finally { copies.ForEach(DeleteTemporary); }
    }

    /// <summary>The picture a video starts or ends with; of a video its last frame. With a size it has exactly this one.</summary>
    public async Task<MediaStill> GetStillAsync(MediaSource source, (int Width, int Height)? size = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var copies = new List<string>();
        try
        {
            var path = await ShareAsync(source, copies, cancellationToken).ConfigureAwait(false);
            var result = await _workers.GetStillAsync(new(path, source.Video, size?.Width, size?.Height), cancellationToken).ConfigureAwait(false);
            var still = Path.GetFullPath(Path.Combine(_options.ResolvedWorkerDataDirectory,
                result.Artifacts.Single().RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            return IsShared(still) ? new(still, result.Metadata.GetProperty("width").GetInt32(), result.Metadata.GetProperty("height").GetInt32())
                : throw new InvalidDataException("Worker artifact path escaped the configured data scope.");
        }
        finally { copies.ForEach(DeleteTemporary); }
    }

    internal static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover in the worker's folder is only wasted space.
        }
    }

    /// <summary>The media worker sees uploads and its own folder; everything else is copied there for the moment.</summary>
    private async Task<string> ShareAsync(MediaSource source, List<string> copies, CancellationToken cancellationToken)
    {
        if (source.UploadId is { } upload) return $"uploads/{upload}/payload.bin";
        var path = Path.GetFullPath(source.Path);
        if (!IsShared(path))
        {
            Directory.CreateDirectory(_options.WorkerArtifactDirectory);
            var copy = Path.Combine(_options.WorkerArtifactDirectory, $"source-{Guid.NewGuid():N}.bin");
            copies.Add(copy);
            await using var input = File.OpenRead(path);
            await using var output = File.Create(copy);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            path = copy;
        }
        return Path.GetRelativePath(_options.ResolvedWorkerDataDirectory, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    private bool IsShared(string path) => path.StartsWith(Path.GetFullPath(_options.WorkerArtifactDirectory)
        .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
