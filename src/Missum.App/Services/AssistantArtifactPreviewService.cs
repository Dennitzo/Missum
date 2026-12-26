using Missum.Core.Contracts;
using Missum.Core.Models;
using System.Security.Cryptography;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace Missum.App.Services;

public sealed record AssistantArtifactPreview(string Url, string? PosterUrl = null);

public sealed class AssistantArtifactPreviewService : IDisposable
{
    public const string VirtualHost = "assistant-preview.local";
    private readonly IChatArtifactRepository _artifacts;
    private readonly IBinaryObjectStore _blobs;
    private readonly AssistantArtifactOriginalResolver? _originals;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public string CacheRoot { get; }

    public AssistantArtifactPreviewService(
        IChatArtifactRepository artifacts,
        IBinaryObjectStore blobs)
        : this(artifacts, blobs, Path.Combine(App.Current.DataDirectory, "PreviewCache", "Artifacts"))
    {
    }

    public AssistantArtifactPreviewService(IChatArtifactRepository artifacts, IBinaryObjectStore blobs,
        AssistantArtifactOriginalResolver originals)
        : this(artifacts, blobs, Path.Combine(App.Current.DataDirectory, "PreviewCache", "Artifacts"), originals)
    {
    }

    public async Task<ChatArtifact> ResolveOriginalArtifactAsync(Guid artifactId, CancellationToken token)
    {
        var artifact = await _artifacts.GetAsync(artifactId, token).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Das lokale Artefakt wurde nicht gefunden.");
        return _originals is null ? artifact : await _originals.ResolveAsync(artifact, token).ConfigureAwait(false);
    }

    internal AssistantArtifactPreviewService(
        IChatArtifactRepository artifacts,
        IBinaryObjectStore blobs,
        string cacheRoot,
        AssistantArtifactOriginalResolver? originals = null)
    {
        _artifacts = artifacts;
        _blobs = blobs;
        _originals = originals;
        CacheRoot = cacheRoot;
    }

    public async Task<AssistantArtifactPreview> PrepareAsync(Guid artifactId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var artifact = await _artifacts.GetAsync(artifactId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Das lokale Artefakt wurde nicht gefunden.");
            var directory = Path.Combine(CacheRoot, artifact.Id.ToString("N"));
            Directory.CreateDirectory(directory);
            if (artifact.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                var path = Path.Combine(directory, "preview.png");
                if (!File.Exists(path))
                {
                    await WriteImagePreviewAsync(artifact.BlobId, path, cancellationToken).ConfigureAwait(false);
                }
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                return new(BuildImageDataUrl(bytes));
            }
            if (artifact.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                var audioName = "media" + ResolveMediaExtension(artifact.ContentType, artifact.FileName, ".wav");
                var audioPath = Path.Combine(directory, audioName);
                if (!File.Exists(audioPath) || new FileInfo(audioPath).Length != artifact.Length)
                {
                    await WriteOriginalAsync(artifact.BlobId, audioPath, cancellationToken).ConfigureAwait(false);
                }
                return new(ToUrl(artifact.Id, audioName));
            }
            if (artifact.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                var videoName = "media" + ResolveMediaExtension(artifact.ContentType, artifact.FileName, ".mp4");
                var videoPath = Path.Combine(directory, videoName);
                if (!File.Exists(videoPath) || new FileInfo(videoPath).Length != artifact.Length)
                {
                    await WriteOriginalAsync(artifact.BlobId, videoPath, cancellationToken).ConfigureAwait(false);
                }
                var posterPath = Path.Combine(directory, "poster.jpg");
                if (!File.Exists(posterPath))
                {
                    try
                    {
                        await WriteVideoPosterAsync(videoPath, posterPath, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (
                        exception is not OperationCanceledException and not OutOfMemoryException)
                    {
                        // Ein fehlender Windows-Thumbnail-Codec darf die eigentliche
                        // MP4-Wiedergabe nicht verhindern. Das Video funktioniert auch
                        // ohne Poster und kann später erneut materialisiert werden.
                    }
                }
                return new(ToUrl(artifact.Id, videoName), File.Exists(posterPath) ? ToUrl(artifact.Id, "poster.jpg") : null);
            }
            throw new NotSupportedException("Für diesen Artefakttyp ist keine Vorschau verfügbar.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The file a click opens: the original, or the video behind the picture of an analyzed one.</summary>
    public async Task<string> MaterializeOriginalAsync(Guid artifactId, CancellationToken cancellationToken)
    {
        var original = await ResolveOriginalArtifactAsync(artifactId, cancellationToken).ConfigureAwait(false);
        if (_originals is not null && AssistantArtifactOriginalResolver.IsPoster(original))
        {
            var (path, stored) = await _originals.FindVideoAsync(original, cancellationToken).ConfigureAwait(false);
            if (path is not null) return path;
            original = stored!;
        }
        return await MaterializeAsync(original, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A stored file as it is, under its own name.</summary>
    internal async Task<string> MaterializeAsync(ChatArtifact artifact, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.Combine(CacheRoot, artifact.Id.ToString("N"));
            Directory.CreateDirectory(directory);
            var extension = SafeExtension(artifact.FileName, artifact.ContentType);
            // The opened file carries the image's own name (the viewer shows it), not the cache's "original".
            var path = Path.Combine(directory, SafeStem(artifact.FileName) + extension);
            var valid = false;
            if (File.Exists(path) && new FileInfo(path).Length == artifact.Length)
            {
                await using var cached = File.OpenRead(path);
                valid = Convert.ToHexStringLower(await SHA256.HashDataAsync(cached, cancellationToken).ConfigureAwait(false))
                    .Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase);
            }
            if (!valid)
            {
                await WriteOriginalAsync(artifact.BlobId, path, cancellationToken).ConfigureAwait(false);
            }
            return path;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteImagePreviewAsync(Guid blobId, string destination, CancellationToken cancellationToken)
    {
        await using var source = await _blobs.OpenReadAsync(blobId, cancellationToken).ConfigureAwait(false);
        using var random = source.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(random);
        var scale = Math.Min(1d, Math.Min(1280d / decoder.PixelWidth, 1280d / decoder.PixelHeight));
        var width = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale));
        var height = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, true))
        using (var output = file.AsRandomAccessStream())
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, decoder.DpiX, decoder.DpiY, pixels.DetachPixelData());
            await encoder.FlushAsync();
        }
        File.Move(temporary, destination, true);
    }

    private async Task WriteOriginalAsync(Guid blobId, string destination, CancellationToken cancellationToken)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
        {
            await _blobs.ExportAsync(blobId, file, cancellationToken).ConfigureAwait(false);
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        File.Move(temporary, destination, true);
    }

    private static async Task WriteVideoPosterAsync(string videoPath, string destination, CancellationToken cancellationToken)
    {
        var file = await StorageFile.GetFileFromPathAsync(videoPath);
        using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.VideosView, 640, ThumbnailOptions.UseCurrentScale);
        if (thumbnail.Size == 0) return;
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                await thumbnail.AsStreamForRead().CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, destination, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string ToUrl(Guid id, string fileName) =>
        $"https://{VirtualHost}/{id:N}/{Uri.EscapeDataString(fileName)}";

    internal static string ResolveMediaExtension(string contentType, string fileName, string fallback)
    {
        var known = contentType.Trim().ToLowerInvariant() switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
            "audio/mpeg" => ".mp3",
            "audio/mp4" or "audio/x-m4a" => ".m4a",
            "audio/ogg" => ".ogg",
            "audio/webm" => ".webm",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            _ => null,
        };
        return known ?? Extension(fileName) ?? fallback;
    }

    /// <summary>The ending of a file name, or null when it has none that is safe. Digits belong to it: .mp4 and .mp3 opened as pictures without them.</summary>
    private static string? Extension(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is { Length: >= 2 and <= 10 } extension
        && extension[1..].All(char.IsAsciiLetterOrDigit) ? extension : null;

    private static string SafeStem(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName));
        stem = new string([.. stem.Select(static character => Path.GetInvalidFileNameChars().Contains(character) || char.IsControl(character) ? '_' : character)]).Trim(' ', '.');
        if (stem.Length > 96) stem = stem[..96].TrimEnd(' ', '.');
        return stem.Length == 0 ? "original" : stem;
    }

    private static string SafeExtension(string fileName, string contentType) =>
        Extension(fileName) ?? contentType.Trim().ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            "image/tiff" => ".tiff",
            _ => ".png",
        };

    internal static string BuildImageDataUrl(ReadOnlySpan<byte> pngBytes) =>
        "data:image/png;base64," + Convert.ToBase64String(pngBytes);

    public void Dispose() => _gate.Dispose();
}
