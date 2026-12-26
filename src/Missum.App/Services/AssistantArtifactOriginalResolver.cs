using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>Recovers a legacy analysis thumbnail only from its recorded upload, retaining the thumbnail unchanged.</summary>
public sealed partial class AssistantArtifactOriginalResolver : IDisposable
{
    private const long MaximumOriginalBytes = 32L * 1024 * 1024;
    private readonly IChatArtifactRepository _artifacts;
    private readonly IChatRepository _chats;
    private readonly Func<string, CancellationToken, Task<(ArtifactDescriptor Descriptor, byte[] Content)>> _fetch;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AssistantArtifactOriginalResolver(IChatArtifactRepository artifacts, IChatRepository chats, MissumAiConnectionService connection)
        : this(artifacts, chats, async (uploadId, token) =>
        {
            using var client = await connection.CreateArtifactClientAsync(token).ConfigureAwait(false);
            var descriptor = await client.ExportOriginalUploadAsync(uploadId, token).ConfigureAwait(false);
            if (!descriptor.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || descriptor.Length is <= 0 or > MaximumOriginalBytes)
                throw new InvalidDataException("Die Originalbild-Metadaten sind ungültig.");
            var path = Path.Combine(Path.GetTempPath(), "missum-original-" + Guid.NewGuid().ToString("N"));
            try
            {
                await client.DownloadArtifactAsync(descriptor.ArtifactId, path, cancellationToken: token).ConfigureAwait(false);
                if (new FileInfo(path).Length != descriptor.Length) throw new InvalidDataException("Das Originalbild ist unvollständig.");
                return (descriptor, await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }) { }

    internal AssistantArtifactOriginalResolver(IChatArtifactRepository artifacts, IChatRepository chats,
        Func<string, CancellationToken, Task<(ArtifactDescriptor Descriptor, byte[] Content)>> fetch)
    { _artifacts = artifacts; _chats = chats; _fetch = fetch; }

    public async Task<ChatArtifact> ResolveAsync(ChatArtifact artifact, CancellationToken token)
    {
        if (!IsThumbnail(artifact)) return artifact;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var peers = await _artifacts.ListForMessageAsync(artifact.MessageId, token).ConfigureAwait(false);
            var existing = peers.FirstOrDefault(item => item.Id != artifact.Id && item.MessageId == artifact.MessageId
                && item.Metadata?.GetValueOrDefault("role") == "original"
                && (item.Metadata?.GetValueOrDefault("replacesArtifactId") == artifact.Id.ToString("D")
                    || artifact.Metadata?.GetValueOrDefault("originalArtifactId") == item.ServerArtifactId));
            if (existing is not null && existing.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return existing;
            var message = await _chats.GetMessageAsync(artifact.MessageId, token).ConfigureAwait(false);
            var step = message?.ToolSteps?.FirstOrDefault(item => item.Id == artifact.StepId
                && item.Tool is "media.analyze" or "media.inspect");
            if ((ListedFile(step?.OutputJson, artifact.Metadata?.GetValueOrDefault("sourceUploadId"), "kind")
                ?? JsonString(step?.OutputJson, "kind", unwrapResult: true)) is { } kind && kind != "image") return artifact;
            var uploadId = SourceUpload(artifact, step)
                ?? JsonString(step?.InputJson, "uploadId", unwrapResult: false);
            if (step is null || string.IsNullOrWhiteSpace(uploadId))
                throw new InvalidOperationException("Das Originalbild ist für diese ältere Bildvorschau nicht mehr zugeordnet. Die Miniatur ist kein Originalbild.");
            var sameUpload = peers.FirstOrDefault(item => item.MessageId == artifact.MessageId
                && item.Metadata?.GetValueOrDefault("role") == "original"
                && item.Metadata.GetValueOrDefault("sourceUploadId") == uploadId);
            if (sameUpload is not null) return sameUpload;
            if (message is not null && await RecoverVerifiedWorkspaceImageAsync(artifact, message, uploadId, token).ConfigureAwait(false) is { } recovered)
                return recovered;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            (ArtifactDescriptor descriptor, byte[] content) = await _fetch(uploadId, timeout.Token).ConfigureAwait(false);
            if (!descriptor.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || descriptor.Length is <= 0 or > MaximumOriginalBytes || content.LongLength != descriptor.Length
                || descriptor.Metadata?.GetValueOrDefault("sourceUploadId") != uploadId)
                throw new InvalidDataException("Das Originalbild gehört nicht zum gespeicherten Bildaufruf.");
            var metadata = new Dictionary<string, string>(descriptor.Metadata!, StringComparer.Ordinal)
            { ["role"] = "original", ["replacesArtifactId"] = artifact.Id.ToString("D") };
            await using var input = new MemoryStream(content, writable: false);
            return await _artifacts.ImportAsync(artifact.MessageId, descriptor.ArtifactId, descriptor.FileName,
                descriptor.MediaType, descriptor.Sha256, descriptor.Length, artifact.Provider, artifact.StepId,
                metadata, input, token).ConfigureAwait(false);
        }
        catch (Missum.Ai.Client.MissumAiApiException exception) when (exception.Problem?.Status == 404)
        { throw new InvalidOperationException("Das Originalbild ist nicht mehr auf dem Server verfügbar. Die gespeicherte Miniatur kann die Originalauflösung nicht wiederherstellen.", exception); }
        finally { _gate.Release(); }
    }

    internal static IReadOnlyList<ChatArtifact> DisplayArtifacts(IReadOnlyList<ChatArtifact> artifacts,
        IReadOnlyList<AssistantToolStep>? steps = null)
    {
        var originals = artifacts.Where(item => item.Metadata?.GetValueOrDefault("role") == "original").ToArray();
        // Older chats keep every frame the model saw of a video; the first one stands for it.
        var videos = new HashSet<(string?, string?)>();
        return artifacts.Where(item => !originals.Any(original => original.MessageId == item.MessageId && original.Id != item.Id
            && (original.Metadata?.GetValueOrDefault("replacesArtifactId") == item.Id.ToString("D")
                || IsThumbnail(item) && (item.Metadata?.GetValueOrDefault("originalArtifactId") == original.ServerArtifactId
                    || RecordedUpload(item, steps) is { } upload && original.Metadata?.GetValueOrDefault("sourceUploadId") == upload))))
            .Where(item => item.Metadata?.ContainsKey("timecodeSeconds") != true
                || videos.Add((item.StepId, item.Metadata.GetValueOrDefault("sourceUploadId")))).Select(Presented).ToArray();
    }

    /// <summary>
    /// The media worker names every exported original "original.png". The chat shows the name the
    /// image had when Missum loaded it: media.analyze reports it as primaryUpload.fileName,
    /// and the loading step itself still knows the file path.
    /// </summary>
    internal static string DisplayFileName(ChatArtifact artifact, IReadOnlyList<AssistantToolStep>? steps)
    {
        var role = artifact.Metadata?.GetValueOrDefault("role");
        if (steps is null || role is not ("original" or "thumbnail")
            || !Path.GetFileNameWithoutExtension(artifact.FileName).StartsWith(role, StringComparison.OrdinalIgnoreCase))
            return artifact.FileName;
        var step = steps.FirstOrDefault(item => item.Id == artifact.StepId && item.Tool is "media.analyze" or "media.inspect");
        var name = ListedFile(step?.OutputJson, artifact.Metadata?.GetValueOrDefault("sourceUploadId"), "name") ?? PrimaryUploadFileName(step?.OutputJson);
        if (string.IsNullOrWhiteSpace(name) && RecordedUpload(artifact, steps) is { } uploadId)
        {
            var input = steps.LastOrDefault(item => item.Tool == "image.input" && LoadedUpload(item, uploadId));
            name = ListedFile(input?.OutputJson, uploadId, "sourcePath") ?? JsonString(input?.OutputJson, "sourcePath", true)
                ?? JsonString(input?.InputJson, "path", false);
        }
        name = string.IsNullOrWhiteSpace(name) ? null : Path.GetFileName(name.Replace('\\', '/').TrimEnd('/'));
        return string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? artifact.FileName : name;
    }

    private static string? PrimaryUploadFileName(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result)) root = result;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("primaryUpload", out var upload)
                && upload.ValueKind == JsonValueKind.Object && upload.TryGetProperty("fileName", out var name)
                && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? RecordedUpload(ChatArtifact artifact, IReadOnlyList<AssistantToolStep>? steps)
    {
        var step = steps?.FirstOrDefault(item => item.Id == artifact.StepId && item.Tool is "media.analyze" or "media.inspect");
        return SourceUpload(artifact, step) ?? JsonString(step?.InputJson, "uploadId", false);
    }

    /// <summary>The upload a picture was made from. A step with several files names one of them; each picture knows its own.</summary>
    private static string? SourceUpload(ChatArtifact artifact, AssistantToolStep? step)
    {
        var own = artifact.Metadata?.GetValueOrDefault("sourceUploadId");
        return own is not null && ListedFile(step?.OutputJson, own, "uploadId") is not null ? own
            : JsonString(step?.OutputJson, "resolvedUploadId", true) ?? own;
    }

    private static bool LoadedUpload(AssistantToolStep step, string uploadId) =>
        JsonString(step.OutputJson, "uploadId", true) == uploadId || ListedFile(step.OutputJson, uploadId, "uploadId") is not null;

    /// <summary>A text field of the file with this upload in a step that lists several files.</summary>
    private static string? ListedFile(string? json, string? uploadId, string field)
    {
        if (string.IsNullOrWhiteSpace(json) || uploadId is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result)) root = result;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return null;
            foreach (var file in files.EnumerateArray())
                if (file.ValueKind == JsonValueKind.Object && file.TryGetProperty("uploadId", out var id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() == uploadId)
                    return file.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsThumbnail(ChatArtifact artifact) => artifact.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        && string.Equals(artifact.Metadata?.GetValueOrDefault("role"), "thumbnail", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => _gate.Dispose();

    private static string? JsonString(string? json, string name, bool unwrapResult)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (unwrapResult && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result)) root = result;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
