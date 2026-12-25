namespace Missum.Ai.Server.Core.Models;

public sealed partial class ModelRuntimeClient
{
    private const long MaximumPictureBytes = 25L * 1024 * 1024;

    /// <summary>
    /// Reads the pictures of a conversation for one native request. Every request sends every picture again unchanged:
    /// the native server recognizes them by their content and evaluates only what is new. A model without vision, or a
    /// picture that is gone, gets a line of text instead of an error.
    /// </summary>
    private async Task<IReadOnlyList<LmChatMessage>> LoadPicturesAsync(string instanceId,
        IReadOnlyList<LmChatMessage> messages, CancellationToken cancellationToken)
    {
        if (!messages.Any(static message => message.Pictures is { Count: > 0 })) return messages;
        bool seesPictures;
        lock (_cacheLock) seesPictures = !_runtimeCatalog.TryGetValue(instanceId, out var entry) || entry.SupportsVision;
        var loaded = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        var result = messages.ToArray();
        for (var index = 0; index < result.Length; index++)
        {
            if (result[index].Pictures is not { Count: > 0 } pictures) continue;
            var data = new byte[]?[pictures.Count];
            for (var item = 0; item < data.Length; item++)
            {
                var picture = pictures[item];
                if (!seesPictures || picture.Dropped) continue;
                if (!loaded.TryGetValue(picture.ArtifactId, out var bytes))
                    loaded[picture.ArtifactId] = bytes = await ReadPictureAsync(picture.ArtifactId, cancellationToken).ConfigureAwait(false);
                data[item] = bytes;
            }
            // Only this request leaves the pictures out; a model with vision sees them again in a later turn.
            result[index] = (seesPictures ? result[index] : ConversationPictures.Drop(result[index])) with { PictureData = data };
        }
        return result;
    }

    private async Task<byte[]?> ReadPictureAsync(string artifactId, CancellationToken cancellationToken)
    {
        if (_artifacts is null) return null;
        try
        {
            if (await _artifacts.ResolveAsync(artifactId, cancellationToken).ConfigureAwait(false) is not { } file
                || new FileInfo(file.Path) is not { Exists: true, Length: > 0 and <= MaximumPictureBytes }) return null;
            var bytes = await File.ReadAllBytesAsync(file.Path, cancellationToken).ConfigureAwait(false);
            _ = DetectImageMediaType(bytes);
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The message text followed by each picture with its name.</summary>
    private static object[] PictureContent(LmChatMessage message)
    {
        var pictures = message.Pictures!;
        var content = new List<object>(1 + pictures.Count * 2) { new { type = "text", text = message.Content ?? string.Empty } };
        for (var index = 0; index < pictures.Count; index++)
        {
            var bytes = message.PictureData is { } data && index < data.Count ? data[index] : null;
            content.Add(new { type = "text", text = ConversationPictures.Label(index + 1, pictures[index], shown: bytes is not null) });
            if (bytes is not null)
                content.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:{DetectImageMediaType(bytes)};base64,{Convert.ToBase64String(bytes)}" },
                });
        }
        return content.ToArray();
    }

    /// <summary>
    /// The native server refused the request because of a picture. A picture stays in the conversation, so the same
    /// request would fail again and again: the run goes on without pictures instead.
    /// </summary>
    internal static bool IsPictureFailure(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
            if (IsNonFiniteOutput(exception) || exception is HttpRequestException
                && PictureFailures.Any(text => exception.Message.Contains(text, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    // Wording of llama.cpp and its multimodal library (mtmd) for pictures they cannot take.
    private static readonly string[] PictureFailures =
    [
        "image input is not supported", "failed to load image", "failed to process image", "failed to decode image",
        "unable to make embeddings", "number of bitmaps", "number of media markers", "mmproj", "mtmd",
        "Failed to tokenize prompt",
    ];
}
