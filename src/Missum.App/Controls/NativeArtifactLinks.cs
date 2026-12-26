using System.Net;
using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.System;

namespace Missum.App.Controls;

/// <summary>
/// The files of a tool step or a message as a row of small thumbnails. A click opens the stored original in its default
/// program; payload URLs are never opened.
/// </summary>
public sealed partial class NativeArtifactLinks : StackPanel
{
    private const int MaximumPreviewRetries = 2;
    private const int KnownPictureCount = 160;

    // Pictures shown before are there at once when the reader scrolls back or returns to a chat. Only the display thread uses them.
    private static readonly Dictionary<(Guid? Message, Guid File), KnownPicture> KnownPictures = [];
    private static readonly Queue<(Guid? Message, Guid File)> KnownOrder = new();
    // Videos open a decoder each; a chat with many of them loads them a few at a time.
    private static readonly SemaphoreSlim Decoding = new(3, 3);

    private readonly IChatArtifactRepository _artifacts;
    private readonly AssistantArtifactPreviewService _previews;
    private readonly Guid? _messageId;
    private readonly NativeThumbnailRow _row = new();
    // Collapsed while closed: a closed bar still takes the gap to the row.
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = true, IsOpen = false, Visibility = Visibility.Collapsed };
    private readonly Dictionary<Guid, NativeArtifactThumbnail> _tiles = [];
    private readonly HashSet<Guid> _opening = [];
    private Func<StorageFile, Task<bool>>? _openFileSmokeAdapter;
    private Func<Guid, CancellationToken, Task>? _beforePreviewSmokeAdapter;

    private sealed record KnownPicture(BitmapImage Source, double Ratio, double Scale);

    /// <summary>The tiles in the order they are shown.</summary>
    internal IReadOnlyList<NativeArtifactThumbnail> Thumbnails =>
        [.. _row.Children.Select(button => _tiles.Values.Single(tile => ReferenceEquals(tile.Button, button)))];

    /// <summary>The height of a row before its first layout, from the number of files and a common shape.</summary>
    internal static double EstimatedHeight(int files, double width)
    {
        var perLine = Math.Max(1, (int)((width + NativeThumbnailRow.Gap) / (120 + NativeThumbnailRow.Gap)));
        var lines = Math.Max(1, (files + perLine - 1) / perLine);
        return lines * NativeArtifactThumbnail.TileHeight + (lines - 1) * NativeThumbnailRow.Gap;
    }

    internal Func<StorageFile, Task<bool>>? OpenFileSmokeAdapter
    {
        set { RequireSmokeAdapter(value); _openFileSmokeAdapter = value; }
    }

    internal Func<Guid, CancellationToken, Task>? BeforePreviewSmokeAdapter
    {
        set { RequireSmokeAdapter(value); _beforePreviewSmokeAdapter = value; }
    }

    private static void RequireSmokeAdapter(Delegate? adapter)
    {
        if (adapter is not null && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Testadapter der Dateivorschau sind ausschließlich im isolierten Portable-Smoke erlaubt.");
    }

    /// <param name="artifactsArray">The message's artifacts JSON array, or an absent/null value.</param>
    /// <param name="messageId">Owning message, checked against the repository before opening a file.</param>
    public NativeArtifactLinks(JsonElement artifactsArray, Guid? messageId = null)
        : this(ReadArray(artifactsArray), messageId) { }

    public NativeArtifactLinks(JsonElement[] artifacts, Guid? messageId = null)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        _artifacts = App.Current.GetService<IChatArtifactRepository>();
        _previews = App.Current.GetService<AssistantArtifactPreviewService>();
        _messageId = messageId;
        Spacing = 8;
        NativeNotice.Attach(_error);
        _error.Closed += (_, _) => _error.Visibility = Visibility.Collapsed;
        Children.Add(_row);
        Children.Add(_error);
        Loaded += (_, _) =>
        {
            if (!IsLoaded) return;
            foreach (var (id, tile) in _tiles)
            {
                tile.GaveUp = false;
                StartPreview(id, tile);
            }
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            foreach (var tile in _tiles.Values) tile.CancelLoading();
        };
        UpdateArtifacts(artifacts);
    }

    public void UpdateArtifacts(JsonElement artifactsArray) => UpdateArtifacts(ReadArray(artifactsArray));

    /// <summary>Updates the files while preserving existing tiles during response streaming.</summary>
    public void UpdateArtifacts(JsonElement[] artifacts)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        var desired = new List<Button>();
        var seen = new HashSet<Guid>();
        foreach (var artifact in artifacts)
        {
            if (!Guid.TryParse(ReadString(artifact, "id"), out var id) || id == Guid.Empty || !seen.Add(id)) continue;
            if (!_tiles.TryGetValue(id, out var tile))
            {
                // OpenArtifactAsync handles expected failures in the inline InfoBar.
                _tiles.Add(id, tile = new NativeArtifactThumbnail(() => _ = OpenArtifactAsync(id)));
                AutomationProperties.SetAutomationId(tile.Button, "artifact-" + id.ToString("N"));
            }
            long? length = artifact.TryGetProperty("length", out var size) && size.ValueKind == JsonValueKind.Number
                && size.TryGetInt64(out var count) && count >= 0 ? count : null;
            tile.Update(ReadString(artifact, "fileName"), ReadString(artifact, "contentType"), length, ReadString(artifact, "sha256"));
            StartPreview(id, tile);
            desired.Add(tile.Button);
        }
        foreach (var stale in _tiles.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            _tiles[stale].Dispose();
            _row.Children.Remove(_tiles[stale].Button);
            _tiles.Remove(stale);
        }
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < _row.Children.Count && ReferenceEquals(_row.Children[index], desired[index])) continue;
            _row.Children.Remove(desired[index]);
            _row.Children.Insert(index, desired[index]);
        }
        Visibility = desired.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StartPreview(Guid id, NativeArtifactThumbnail tile)
    {
        if (!IsLoaded || !tile.IsVisual || tile.HasPicture || tile.IsLoadingPicture || tile.GaveUp) return;
        KnownPicture? known = null;
        if (_beforePreviewSmokeAdapter is null && KnownPictures.TryGetValue((_messageId, id), out known) && known.Scale >= DisplayScale)
        {
            tile.Show(known.Source, known.Ratio);
            return;
        }
        var (version, token) = tile.BeginLoading();
        if (known is not null) tile.ExpectShape(known.Ratio);
        _ = LoadPreviewAsync(id, tile, version, token);
    }

    private double DisplayScale => XamlRoot?.RasterizationScale ?? 1;

    private async Task LoadPreviewAsync(Guid id, NativeArtifactThumbnail tile, long version, CancellationToken token)
    {
        try
        {
            for (var retry = 0; ; retry++)
            {
                try
                {
                    await LoadPreviewAttemptAsync(id, tile, version, token);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    if (!IsCurrentPreview(id, tile, version, token)) return;
                    var transient = IsTransientImageFailure(exception);
                    var message = DescribeImageFailure(exception);
                    if (!transient || retry >= MaximumPreviewRetries)
                    {
                        tile.GaveUp = true;
                        tile.ShowNamed(NativeText.Format("Keine Vorschau: {0}", "No preview: {0}", message)
                            + (transient ? "\n" + NativeText.Select("Ein Klick versucht es erneut.", "Click to try again.") : ""));
                        return;
                    }
                    var delay = TimeSpan.FromSeconds(1 << retry);
                    var seconds = (int)delay.TotalSeconds;
                    tile.ShowRetry(message + "\n" + (seconds == 1 ? NativeText.Select("Erneuter Versuch in 1 Sekunde …", "Trying again in 1 second…")
                        : NativeText.Format("Erneuter Versuch in {0} Sekunden …", "Trying again in {0} seconds…", seconds)));
                    await Task.Delay(delay, token);
                    if (!IsCurrentPreview(id, tile, version, token)) return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { tile.EndLoading(version); }
    }

    private async Task LoadPreviewAttemptAsync(Guid id, NativeArtifactThumbnail tile, long version, CancellationToken token)
    {
        // Image URLs and paths in a model payload never authorize access.
        // The repository and owning message select the original local blob.
        var sourceArtifact = await _artifacts.GetAsync(id, token)
            ?? throw new InvalidOperationException((tile.IsVideo ? "Das Video" : "Das Originalbild") + " ist nicht mehr lokal vorhanden.");
        if (_messageId is { } expectedSourceMessage && sourceArtifact.MessageId != expectedSourceMessage)
            throw new InvalidOperationException((tile.IsVideo ? "Das Video" : "Das Bild") + " gehört nicht zu dieser Nachricht.");
        if (!IsCurrentPreview(id, tile, version, token)) return;
        // Only pictures can have a smaller stand-in whose original is still to be fetched. An analyzed video brings its picture.
        var artifact = tile.IsVideo ? sourceArtifact : await _previews.ResolveOriginalArtifactAsync(id, token);
        var shown = AssistantArtifactOriginalResolver.Presented(artifact);
        if (_messageId is { } expectedMessage && artifact.MessageId != expectedMessage)
            throw new InvalidOperationException("Das Bild gehört nicht zu dieser Nachricht.");
        if (!IsCurrentPreview(id, tile, version, token)) return;
        tile.UpdateResolvedLabels(shown.FileName, shown.ContentType, shown.Length);
        if (!shown.ContentType.StartsWith(tile.IsVideo ? "video/" : "image/", StringComparison.OrdinalIgnoreCase))
        {
            tile.GaveUp = true;
            tile.ShowNamed();
            return;
        }
        if (_beforePreviewSmokeAdapter is { } beforePreview) await beforePreview(id, token);
        if (!IsCurrentPreview(id, tile, version, token)) return;
        var file = await StorageFile.GetFileFromPathAsync(await _previews.MaterializeAsync(artifact, token)).AsTask(token);
        var scale = DisplayScale;
        await Decoding.WaitAsync(token);
        KnownPicture? picture;
        try
        {
            picture = artifact.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                ? await ReadPosterAsync(file, scale, token) : await ReadPictureAsync(file, scale, token);
        }
        finally { Decoding.Release(); }
        if (!IsCurrentPreview(id, tile, version, token)) return;
        if (picture is null)
        {
            tile.GaveUp = true;
            tile.ShowNamed();
            return;
        }
        Remember((_messageId, id), picture);
        tile.Show(picture.Source, picture.Ratio);
    }

    private static void Remember((Guid? Message, Guid File) key, KnownPicture picture)
    {
        if (!KnownPictures.ContainsKey(key)) KnownOrder.Enqueue(key);
        KnownPictures[key] = picture;
        if (KnownOrder.Count > KnownPictureCount) KnownPictures.Remove(KnownOrder.Dequeue());
    }

    private static async Task<KnownPicture> ReadPictureAsync(StorageFile file, double scale, CancellationToken token)
    {
        using var stream = await file.OpenAsync(FileAccessMode.Read).AsTask(token);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        var (width, height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        if (width == 0 || height == 0) throw new InvalidOperationException("Das Bild hat keine gültige Größe.");
        var (decodeWidth, decodeHeight) = DecodeSize(width, height, scale);
        var bitmap = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Physical, DecodePixelWidth = decodeWidth, DecodePixelHeight = decodeHeight,
        };
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream).AsTask(token);
        return new(bitmap, (double)width / height, scale);
    }

    /// <summary>A frame from the start of the video; null without a decoder for it. The file can still be opened.</summary>
    private static async Task<KnownPicture?> ReadPosterAsync(StorageFile file, double scale, CancellationToken token)
    {
        try
        {
            var clip = await MediaClip.CreateFromFileAsync(file).AsTask(token);
            var size = clip.GetVideoEncodingProperties();
            if (size.Width == 0 || size.Height == 0) return null;
            var composition = new MediaComposition();
            composition.Clips.Add(clip);
            var (width, height) = DecodeSize(size.Width, size.Height, scale);
            // A little after the start: some videos fade in from black.
            var time = TimeSpan.FromSeconds(Math.Min(.5, composition.Duration.TotalSeconds / 2));
            using var frame = await composition.GetThumbnailAsync(time, width, height, VideoFramePrecision.NearestFrame).AsTask(token);
            var poster = new BitmapImage();
            await poster.SetSourceAsync(frame).AsTask(token);
            return new(poster, (double)size.Width / size.Height, scale);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested) { return null; }
    }

    /// <summary>As many pixels as the tile shows, so that many large pictures stay cheap. Opening uses the untouched original.</summary>
    private static (int Width, int Height) DecodeSize(uint width, uint height, double scale)
    {
        var factor = Math.Max(NativeArtifactThumbnail.WidthOf((double)width / height) / width, NativeArtifactThumbnail.TileHeight / height) * scale;
        factor = Math.Min(Math.Min(1, factor), 4096d / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * factor)), Math.Max(1, (int)Math.Round(height * factor)));
    }

    private static bool IsTransientImageFailure(Exception exception) => exception switch
    {
        TimeoutException or OperationCanceledException => true,
        HttpRequestException http => http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || http.StatusCode is { } status && (int)status >= 500,
        _ => false,
    };

    private static string DescribeImageFailure(Exception exception) => exception switch
    {
        TimeoutException or OperationCanceledException => "Das Laden des Originalbilds hat zu lange gedauert. Der Missum-Bilddienst antwortet noch nicht.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone } =>
            "Das Originalbild ist nicht mehr auf dem Server verfügbar.",
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway } =>
            "Der Missum-Bilddienst ist vorübergehend nicht erreichbar (HTTP 502).",
        HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } =>
            "Der Missum-Bilddienst startet noch oder ist vorübergehend nicht verfügbar (HTTP 503).",
        HttpRequestException { StatusCode: HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout } =>
            "Der Missum-Bilddienst hat nicht rechtzeitig geantwortet. Bitte gleich noch einmal versuchen.",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
            "Der Missum-Bilddienst ist gerade ausgelastet. Bitte gleich noch einmal versuchen.",
        HttpRequestException { StatusCode: { } status } =>
            $"Das Originalbild konnte nicht vom Missum-Bilddienst geladen werden (HTTP {(int)status}).",
        HttpRequestException => "Die Verbindung zum Missum-Bilddienst konnte nicht hergestellt werden. Bitte die Verbindung zum Server prüfen.",
        _ => exception.Message,
    };

    private bool IsCurrentPreview(Guid id, NativeArtifactThumbnail tile, long version, CancellationToken token) =>
        !token.IsCancellationRequested && IsCurrent(id, tile) && tile.Version == version;

    private async Task OpenArtifactAsync(Guid id)
    {
        if (!_tiles.TryGetValue(id, out var tile) || !_opening.Add(id)) return;
        tile.Button.IsEnabled = false;
        _error.IsOpen = false;
        try
        {
            // Resolve the current record: names, paths and URLs supplied by a model
            // are not authority for filesystem access or the owning message.
            var sourceArtifact = await _artifacts.GetAsync(id)
                ?? throw new InvalidOperationException("Die erzeugte Datei ist nicht mehr lokal vorhanden.");
            if (_messageId is { } expectedSourceMessage && sourceArtifact.MessageId != expectedSourceMessage)
                throw new InvalidOperationException("Die erzeugte Datei gehört nicht zu dieser Nachricht.");
            if (!IsCurrent(id, tile)) return;
            var artifact = await _previews.ResolveOriginalArtifactAsync(id, CancellationToken.None);
            if (_messageId is { } expectedMessage && artifact.MessageId != expectedMessage)
                throw new InvalidOperationException("Die erzeugte Datei gehört nicht zu dieser Nachricht.");
            if (!IsCurrent(id, tile)) return;
            var shown = AssistantArtifactOriginalResolver.Presented(artifact);
            tile.UpdateResolvedLabels(shown.FileName, shown.ContentType, shown.Length);
            var path = await _previews.MaterializeOriginalAsync(artifact.Id, CancellationToken.None);
            if (!IsCurrent(id, tile)) return;
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (!IsCurrent(id, tile)) return;
            if (!await (_openFileSmokeAdapter is { } openFile ? openFile(file) : Launcher.LaunchFileAsync(file).AsTask()))
                throw new InvalidOperationException("Die Datei konnte nicht geöffnet werden. Prüfe, ob ein Standardprogramm für dieses Dateiformat eingerichtet ist.");
            if (IsCurrent(id, tile) && tile.IsVisual && !tile.HasPicture)
            {
                // Resolving/opening the original can have started the gateway
                // or recovered a legacy upload after the preview exhausted its
                // limited retry budget. Reuse this tile and the successful file.
                tile.CancelLoading();
                tile.GaveUp = false;
                StartPreview(id, tile);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (IsCurrent(id, tile))
            {
                _error.Title = NativeText.Get("Datei konnte nicht geöffnet werden");
                _error.Message = DescribeImageFailure(exception);
                _error.Visibility = Visibility.Visible;
                _error.IsOpen = true;
            }
        }
        finally
        {
            _opening.Remove(id);
            tile.Button.IsEnabled = true;
        }
    }

    private bool IsCurrent(Guid id, NativeArtifactThumbnail tile) => IsLoaded
        && _tiles.TryGetValue(id, out var current) && ReferenceEquals(current, tile);

    private static JsonElement[] ReadArray(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    private static string ReadString(JsonElement value, string property, string fallback = "") =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString() ?? fallback : fallback;
}
