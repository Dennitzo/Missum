using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Storage;
using Missum.Ai.Server.Core.Workers;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class AgentToolExecutor
{
    internal const string DirectVisionAnalysis =
        "Das Modell sieht das Bild direkt im Gespräch und wertet es dort selbst aus; eine getrennte Analyse entfällt.";

    private static bool IsImage(UploadCompleted upload) =>
        upload.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    internal static string DirectVisionInstruction(int attached, int requested, int references, string? prompt)
    {
        var instruction = attached == 0 ? (requested == 1 ? "Dieses Bild liegt" : "Diese Bilder liegen")
                + " bereits weiter oben im Gespräch (alreadyShownAs). Du siehst " + (requested == 1 ? "es" : "sie") + " dort selbst."
            : (attached == 1 ? "Das Bild folgt direkt auf dieses Ergebnis" : "Die Bilder folgen direkt auf dieses Ergebnis") + "; du siehst "
                + (attached == 1 ? "es" : "sie") + " selbst." + (attached < requested ? " Bilder mit alreadyShownAs liegen bereits weiter oben im Gespräch." : "");
        instruction += " Es gibt keine getrennte Analyse: Beantworte die Prüffrage jetzt selbst. Nenne nur sichtbare Befunde, trenne sie von "
            + "Vermutungen und markiere Verdecktes oder Unscharfes als nicht beurteilbar.";
        if (references > 0)
            instruction += " Vergleiche das zu prüfende Bild Bauteil für Bauteil mit der Referenz (Silhouette, Proportionen, Lage, Ausrichtung, "
                + "Anzahl, Farben, Übergänge) und leite aus jeder Abweichung eine konkrete Änderung mit Richtung und Betrag ab.";
        if (prompt is not null && ModelRuntimeClient.IsScientificPlotRequest(prompt))
            instruction += " Plot: zuerst Achsen, Einheiten, Achsenoffset und Skalierungsfaktor (1e-12 + 1: Tick 0 bedeutet 1) und Legende lesen; "
                + "nur lesbare Werte nennen, Norm- und Randfehler erst nach Abgleich mit den Rohdaten behaupten.";
        return instruction;
    }

    /// <summary>
    /// Pictures the user attached to a message, decoded for the conversation. Anything that is no image, is already shown
    /// or cannot be decoded is left out; the model can still reach it with media.analyze and its uploadId.
    /// </summary>
    internal async Task<IReadOnlyList<ConversationPicture>> PrepareAttachedPicturesAsync(IReadOnlyList<string> uploadIds, string runId,
        IReadOnlyList<ConversationPicture> shownPictures, int maximum, CancellationToken cancellationToken)
    {
        var pictures = new List<ConversationPicture>();
        foreach (var id in uploadIds.Distinct(StringComparer.Ordinal))
        {
            if (pictures.Count >= maximum) break;
            try
            {
                if (await _uploads.GetCompletedAsync(id, cancellationToken).ConfigureAwait(false) is not { } upload || !IsImage(upload)
                    || Known(shownPictures.Concat(pictures), upload) is not null) continue;
                pictures.Add((await PreparePictureAsync(upload, runId, note: null, cancellationToken).ConfigureAwait(false)).Picture);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
            {
                // The message itself names the upload. A picture that cannot be shown must never stop the run.
                _runtime.WriteLog("Warning", "media.attachment_not_shown",
                    $"Run {runId}: Ein angehängtes Bild konnte nicht direkt gezeigt werden: {SanitizeMediaFailureDetail(exception.Message)}");
            }
        }
        return pictures;
    }

    private async Task<(ConversationPicture Picture, ProcessedMediaResult Media)> PreparePictureAsync(UploadCompleted upload,
        string runId, string? note, CancellationToken cancellationToken)
    {
        var media = await _workers.InspectMediaAsync(new WorkerMediaRequest(upload.UploadId, upload.MediaType), runId,
            upload.FileName, cancellationToken).ConfigureAwait(false);
        var file = await ResolveVisionInputAsync(media, cancellationToken).ConfigureAwait(false);
        return (new(file.Descriptor.ArtifactId, upload.UploadId, upload.FileName, upload.Sha256, note), media);
    }

    /// <summary>The pictures and videos an image or video order builds on, without the names of its own entries.</summary>
    private static IEnumerable<string> ReferencesOf(string tool, JsonElement arguments)
    {
        var video = tool == RunProcessor.VideoToolName;
        var orders = video ? VideoSettings.Orders(arguments) : ImageSettings.Orders(arguments);
        return (video
                ? VideoSettings.Parts(arguments).Concat(orders.SelectMany(static order => new[] { VideoSettings.StartImage, VideoSettings.EndImage }
                    .Select(name => LegacyResearchContext.Text(order, name)).Where(static file => file.Length > 0)))
                : orders.SelectMany(ReadReferenceUploadIds))
            .Where(file => !orders.Any(order => IsNamed(order, file)));
    }

    /// <summary>
    /// The source pictures of one image.generate order: an upload, a picture of the project, an image generated earlier (its
    /// project path or artifactId), or the name of an earlier order of the same call. A mistyped id means the picture
    /// attached to the prompt when there is exactly one, as in media.analyze.
    /// </summary>
    internal async Task<IReadOnlyList<ImageReference>> ResolveImageReferencesAsync(IReadOnlyList<JsonElement> orders, int index,
        IReadOnlyList<string>? currentUploadIds, IReadOnlyList<MediaFiles.Loaded> loaded, CancellationToken cancellationToken)
    {
        var references = new List<ImageReference>();
        foreach (var id in ReadReferenceUploadIds(orders[index]))
        {
            var reference = await ResolveReferenceAsync(orders, index, id, currentUploadIds, loaded, images: true, videos: false, cancellationToken).ConfigureAwait(false);
            if (references.All(known => known.Key != reference.Key)) references.Add(reference);
        }
        return references;
    }

    /// <summary>
    /// What the order at <paramref name="index"/> means with one id: an earlier order of the same call by its name, an upload,
    /// a file of the project the app has loaded, or a generated file by its project path or artifactId. Only the allowed
    /// kinds are found.
    /// </summary>
    internal async Task<ImageReference> ResolveReferenceAsync(IReadOnlyList<JsonElement> orders, int index, string id,
        IReadOnlyList<string>? currentUploadIds, IReadOnlyList<MediaFiles.Loaded> loaded, bool images, bool videos, CancellationToken cancellationToken)
    {
        var earlier = Enumerable.Range(0, index).LastOrDefault(item => IsNamed(orders[item], id), -1);
        if (earlier >= 0) return new(id, Order: earlier);
        if (await FindAsync().ConfigureAwait(false) is { } found) return found;
        throw new ImageRuntimeException((Enumerable.Range(index, orders.Count - index).Any(item => IsNamed(orders[item], id))
            ? "image.reference_order: " : "image.reference_missing: ") + id + (LoadedFile(loaded, id)?.Error is { } reason ? $" ({reason.TrimEnd('.')})" : ""));

        bool Fits(string mediaType) => images && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || videos && mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

        async Task<ImageReference?> FindAsync()
        {
            if (await _uploads.GetCompletedAsync(id, cancellationToken).ConfigureAwait(false) is { } upload)
                return Fits(upload.MediaType) ? new(upload.UploadId, upload) : null;
            // As it lies in the project now; the store keeps a generated file as it was drawn.
            if (LoadedFile(loaded, id)?.UploadId is { } uploadId
                && await _uploads.GetCompletedAsync(uploadId, cancellationToken).ConfigureAwait(false) is { } project)
                return Fits(project.MediaType) ? new(project.UploadId, project) : null;
            var path = id.Trim().Replace('\\', '/');
            var folder = Math.Max(path.LastIndexOf(ProjectImageFiles.Folder + "/", StringComparison.OrdinalIgnoreCase),
                path.LastIndexOf(ProjectVideoFiles.Folder + "/", StringComparison.OrdinalIgnoreCase));
            var artifact = folder >= 0
                ? await _artifacts.FindByMetadataAsync(ProjectImageFiles.MetadataKey, path[folder..], cancellationToken).ConfigureAwait(false)
                : await _artifacts.ResolveAsync(id, cancellationToken).ConfigureAwait(false);
            if (artifact is not null && Fits(artifact.Descriptor.MediaType)) return new(artifact.Descriptor.ArtifactId, Artifact: artifact);
            // A path names one certain file; another one in its place would be wrong.
            if (path.Contains('/', StringComparison.Ordinal)) return null;
            var attached = new List<UploadCompleted>();
            foreach (var candidate in (currentUploadIds ?? []).Distinct(StringComparer.Ordinal))
                if (await _uploads.GetCompletedAsync(candidate, cancellationToken).ConfigureAwait(false) is { } known && Fits(known.MediaType)) attached.Add(known);
            return attached.Count == 1 ? new(attached[0].UploadId, attached[0]) : null;
        }
    }

    internal static bool IsNamed(JsonElement order, string id) => order.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
        && name.GetString() is { } text && (string.Equals(text.Trim(), id.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(ImageSettings.FileSlug(text, ""), id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The file of a reference as the media worker takes it.</summary>
    internal static MediaSource SourceOf(ImageReference reference) => reference.Upload is { } upload
        ? new("", upload.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase), upload.UploadId)
        : new(reference.Artifact!.Path, reference.Artifact.Descriptor.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase));

    internal async Task<MediaStill> GetStillAsync(MediaSource source, (int Width, int Height)? size, CancellationToken cancellationToken) =>
        await _workers.GetStillAsync(source, size, cancellationToken).ConfigureAwait(false);

    internal string SharedVideoFolder => _workers.SharedVideoFolder;

    internal Task<ArtifactDescriptor> EncodeVideoAsync(IReadOnlyList<MediaSource> sources, int width, int height, bool sound, string fileName,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken) =>
        _workers.EncodeVideoAsync(sources, width, height, sound, fileName, metadata, cancellationToken);

    internal async Task<ImageReference> ResolveGeneratedImageAsync(string artifactId, CancellationToken cancellationToken) =>
        new(artifactId, Artifact: await _artifacts.ResolveAsync(artifactId, cancellationToken).ConfigureAwait(false)
            ?? throw new ImageRuntimeException("image.reference_missing: " + artifactId));

    /// <summary>The picture of a reference, upright and in a format every program reads, with its size when it is known.</summary>
    internal async Task<(byte[] Data, (int Width, int Height)? Size)> ReadReferencePictureAsync(ImageReference reference, string runId,
        CancellationToken cancellationToken)
    {
        if (reference.Artifact is { } artifact)
        {
            var data = await File.ReadAllBytesAsync(artifact.Path, cancellationToken).ConfigureAwait(false);
            // Generated images are PNG files; their size stands at a fixed place.
            return (data, data.Length > 24 && data[0] == 0x89 && data[1] == 0x50
                ? (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)))
                : null);
        }
        var upload = reference.Upload!;
        var media = await _workers.InspectMediaAsync(new WorkerMediaRequest(upload.UploadId, upload.MediaType), runId,
            upload.FileName, cancellationToken).ConfigureAwait(false);
        var file = await ResolveVisionInputAsync(media, cancellationToken).ConfigureAwait(false);
        return (await File.ReadAllBytesAsync(file.Path, cancellationToken).ConfigureAwait(false),
            (media.Metadata.GetProperty("width").GetInt32(), media.Metadata.GetProperty("height").GetInt32()));
    }

    private static ConversationPicture? Known(IEnumerable<ConversationPicture> pictures, UploadCompleted upload) =>
        pictures.FirstOrDefault(picture => string.Equals(picture.Sha256, upload.Sha256, StringComparison.OrdinalIgnoreCase));

    /// <summary>The media worker's decoded picture: native llama.cpp does not read every original format.</summary>
    private async Task<ArtifactFile> ResolveVisionInputAsync(ProcessedMediaResult media, CancellationToken cancellationToken)
    {
        var descriptor = media.Artifacts.FirstOrDefault(static item =>
                item.Metadata is not null
                && item.Metadata.TryGetValue("role", out var role)
                && string.Equals(role, "vision_input", StringComparison.Ordinal))
            ?? media.Artifacts.FirstOrDefault(static item =>
                item.MediaType is "image/jpeg" or "image/png")
            ?? throw new InvalidDataException("The media worker did not produce a decoded vision image.");
        return await _artifacts.ResolveAsync(descriptor.ArtifactId, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("Decoded vision image payload is missing.");
    }
}

/// <summary>A source picture of an image order: an upload, a generated image, or an earlier order (its index) of the same call.</summary>
internal sealed record ImageReference(string Key, UploadCompleted? Upload = null, ArtifactFile? Artifact = null, int? Order = null);
