using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.App.Services;

public sealed partial class LocalToolBroker
{
    private const int MaximumSightImages = 6;

    /// <summary>
    /// A program integration that hands back pictures of its own work (a multi-view capture of the Unreal
    /// scene, a contact sheet of assets) asks for them to be looked at by adding <c>sight</c> to its result.
    /// Missum uploads those pictures right away and notes each <c>uploadId</c>, so the gateway can analyse
    /// them in the same step: the model gets the finding with the capture instead of spending three more
    /// turns on image.input, media.analyze and a report. Only images inside the session's project folder,
    /// whose content still matches the hash the integration reported, are uploaded.
    /// </summary>
    private async Task<JsonElement> AttachSightUploadsAsync(JsonElement result, string? workspaceRoot,
        Uri? gatewayOverride, CancellationToken cancellationToken)
    {
        if (SightImages(result, workspaceRoot) is not { Count: > 0 } wanted) return result;
        var node = JsonNode.Parse(result.GetRawText())!.AsObject();
        var sight = node["sight"]!.AsObject();
        try
        {
            using var client = gatewayOverride is null
                ? await connection.CreateClientAsync(cancellationToken).ConfigureAwait(false)
                : await connection.CreateClientAsync(gatewayOverride, ensureProfileNativeRuntime: false, cancellationToken).ConfigureAwait(false);
            var uploads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var image in wanted)
            {
                if (!uploads.TryGetValue(image.Path, out var uploadId))
                {
                    var upload = await client.UploadFileAsync(image.Path, image.MediaType, cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(upload.Sha256, image.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Ein Bild wurde nach der Aufnahme verändert.");
                    uploads[image.Path] = uploadId = upload.UploadId;
                }
                if (image.Index is { } index) node["images"]!.AsArray()[index]!.AsObject()["uploadId"] = uploadId;
                else node["uploadId"] = uploadId;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The capture itself succeeded; without uploads the model can still load imagePath itself.
            sight["uploadError"] = exception.Message;
        }
        return JsonSerializer.SerializeToElement(node, JsonOptions);
    }

    internal sealed record SightImage(int? Index, string Path, string MediaType, string Sha256);

    /// <summary>The pictures a result asks to have analysed: its views, or its single image.</summary>
    internal static IReadOnlyList<SightImage>? SightImages(JsonElement result, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("sight", out var sight) || sight.ValueKind != JsonValueKind.Object
            || !sight.TryGetProperty("analyze", out var analyze) || analyze.ValueKind != JsonValueKind.True)
            return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot)) + Path.DirectorySeparatorChar;
        var found = new List<SightImage>();
        if (result.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var image in images.EnumerateArray())
            {
                if (found.Count < MaximumSightImages && Read(image, index) is { } item) found.Add(item);
                index++;
            }
        }
        if (found.Count == 0 && Read(result, null) is { } single) found.Add(single);
        return found;

        SightImage? Read(JsonElement source, int? index)
        {
            if (source.ValueKind != JsonValueKind.Object
                || !source.TryGetProperty("imagePath", out var path) || path.ValueKind != JsonValueKind.String
                || !source.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String)
                return null;
            var mediaType = source.TryGetProperty("mediaType", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString() : null;
            if (mediaType is not ("image/png" or "image/jpeg")) return null;
            string full;
            try { full = Path.GetFullPath(path.GetString()!); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var file = new FileInfo(full);
            return file.Exists && file.Length is > 8 and <= 25L * 1024 * 1024
                ? new SightImage(index, full, mediaType, hash.GetString()!) : null;
        }
    }
}
