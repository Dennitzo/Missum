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

    /// <summary>
    /// media.analyze for a model that sees pictures: the media worker only decodes them, and the next model turn looks at
    /// them itself, with everything it knows about the task. This saves the separate request over the same model, and the
    /// picture stays available for later questions. A picture the conversation already shows is not attached again.
    /// </summary>
    private async Task<AgentToolExecutionResult> ShowPicturesAsync(JsonElement arguments, string runId, UploadCompleted upload,
        string requestedUploadId, string? modelId, IReadOnlyList<ConversationPicture> shownPictures,
        MediaOperationContext context, CancellationToken cancellationToken)
    {
        var references = ReadReferenceUploadIds(arguments);
        var further = ReadUploadIds(arguments, "additionalUploadIds")
            .Where(id => !string.Equals(id, upload.UploadId, StringComparison.Ordinal)).ToArray();
        var pictures = new List<ConversationPicture>();
        var listed = new List<object>();
        IReadOnlyList<ArtifactDescriptor> artifacts = [];
        JsonElement? metadata = null;

        foreach (var id in references)
            _ = await AddAsync(await ResolveImageUploadAsync(id, "referenceUploadIds").ConfigureAwait(false), "Referenz").ConfigureAwait(false);
        if (await AddAsync(upload, references.Count > 0 ? "zu prüfendes Bild" : null).ConfigureAwait(false) is { } processed)
        {
            artifacts = VisibleMediaArtifacts(processed.Artifacts);
            metadata = processed.Metadata;
        }
        foreach (var id in further)
            _ = await AddAsync(await ResolveImageUploadAsync(id, "additionalUploadIds").ConfigureAwait(false), "weitere Ansicht").ConfigureAwait(false);

        var exact = string.Equals(requestedUploadId, upload.UploadId, StringComparison.Ordinal);
        var result = Result(new
        {
            kind = "image",
            directVision = true,
            metadata = new { media = metadata, pipeline = "conversation" },
            analysis = DirectVisionAnalysis,
            primaryUpload = new { uploadId = upload.UploadId, upload.Sha256, upload.FileName, upload.MediaType, upload.Length, exactRequestedUpload = exact },
            referenceImages = references.Count,
            analyzedImages = further.Length + 1,
            images = listed,
            visionModelId = modelId,
            modelId,
            artifacts,
            requestedUploadId = exact ? null : requestedUploadId,
            resolvedUploadId = exact ? null : upload.UploadId,
        }, artifacts, modelId);
        return result with
        {
            Pictures = pictures.Count == 0 ? null : pictures,
            ModelResult = JsonSerializer.SerializeToElement(new
            {
                status = "completed",
                directVision = true,
                images = listed,
                primaryUpload = new { uploadId = upload.UploadId, upload.Sha256, upload.FileName },
                resolvedUploadId = exact ? null : upload.UploadId,
                instruction = DirectVisionInstruction(pictures.Count, listed.Count, references.Count, GetString(arguments, "prompt")),
            }, _jsonOptions),
        };

        async Task<UploadCompleted> ResolveImageUploadAsync(string id, string property)
        {
            context.Stage = "reference_resolution";
            var found = await _uploads.GetCompletedAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Completed upload {id} not found.");
            return IsImage(found) ? found : throw new InvalidDataException(property + " must reference image uploads.");
        }

        async Task<ProcessedMediaResult?> AddAsync(UploadCompleted item, string? note)
        {
            var known = Known(shownPictures.Concat(pictures), item);
            ProcessedMediaResult? media = null;
            if (known is null)
            {
                context.Stage = "media_processing";
                (var picture, media) = await PreparePictureAsync(item, runId, note, cancellationToken).ConfigureAwait(false);
                pictures.Add(picture);
            }
            listed.Add(new
            {
                uploadId = item.UploadId, name = item.FileName, role = note,
                // The model finds it by the line in front of the picture.
                alreadyShownAs = known is null ? null : $"{known.Name} ({known.UploadId})",
            });
            return media;
        }
    }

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

    /// <summary>
    /// The source pictures of one image.generate order: an upload, an image generated earlier (its project path or
    /// artifactId), or the name of an earlier order of the same call. A mistyped id means the picture attached to the
    /// prompt when there is exactly one, as in media.analyze.
    /// </summary>
    internal async Task<IReadOnlyList<ImageReference>> ResolveImageReferencesAsync(IReadOnlyList<JsonElement> orders, int index,
        IReadOnlyList<string>? currentUploadIds, CancellationToken cancellationToken)
    {
        var references = new List<ImageReference>();
        foreach (var id in ReadReferenceUploadIds(orders[index]))
        {
            var earlier = Enumerable.Range(0, index).LastOrDefault(item => IsNamed(orders[item], id), -1);
            var reference = earlier >= 0 ? new ImageReference(id, Order: earlier) : await FindAsync(id).ConfigureAwait(false);
            if (reference is null && Enumerable.Range(index, orders.Count - index).Any(item => IsNamed(orders[item], id)))
                throw new ImageRuntimeException($"image.reference_order: {id}");
            if (reference is null) throw new ImageRuntimeException("image.reference_missing: " + id);
            if (references.All(known => known.Key != reference.Key)) references.Add(reference);
        }
        return references;

        static bool IsNamed(JsonElement order, string id) => order.TryGetProperty("name", out var name) && name.GetString() is { } text
            && (string.Equals(text.Trim(), id.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(ImageSettings.FileSlug(text, ""), id.Trim(), StringComparison.OrdinalIgnoreCase));

        async Task<ImageReference?> FindAsync(string id)
        {
            if (await _uploads.GetCompletedAsync(id, cancellationToken).ConfigureAwait(false) is { } upload)
                return IsImage(upload) ? new(upload.UploadId, upload) : null;
            var path = id.Trim().Replace('\\', '/');
            var folder = path.LastIndexOf(ProjectImageFiles.Folder + "/", StringComparison.OrdinalIgnoreCase);
            var artifact = folder >= 0
                ? await _artifacts.FindByMetadataAsync(ProjectImageFiles.MetadataKey, path[folder..], cancellationToken).ConfigureAwait(false)
                : await _artifacts.ResolveAsync(id, cancellationToken).ConfigureAwait(false);
            if (artifact?.Descriptor.MediaType.StartsWith("image/", StringComparison.Ordinal) == true)
                return new(artifact.Descriptor.ArtifactId, Artifact: artifact);
            // A path names one certain file; another picture in its place would be wrong.
            if (path.Contains('/', StringComparison.Ordinal)) return null;
            var attached = new List<UploadCompleted>();
            foreach (var candidate in (currentUploadIds ?? []).Distinct(StringComparer.Ordinal))
                if (await _uploads.GetCompletedAsync(candidate, cancellationToken).ConfigureAwait(false) is { } known && IsImage(known)) attached.Add(known);
            return attached.Count == 1 ? new(attached[0].UploadId, attached[0]) : null;
        }
    }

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
