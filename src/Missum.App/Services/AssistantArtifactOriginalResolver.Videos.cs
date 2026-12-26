using System.Globalization;
using System.Security.Cryptography;
using Missum.Ai.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// An analyzed video stands in the chat as one picture of it. The video is not copied for that: it stays a file on this
/// computer, or an attachment or generated video of the chat.
/// </summary>
public sealed partial class AssistantArtifactOriginalResolver
{
    internal static bool IsPoster(ChatArtifact artifact) =>
        artifact.Metadata?.GetValueOrDefault("role") == MediaFiles.PosterRole && artifact.Metadata.ContainsKey(MediaFiles.OriginalSha256);

    /// <summary>The file a stored one stands for in the chat: itself, or the video a picture was made of.</summary>
    internal static ChatArtifact Presented(ChatArtifact artifact) => !IsPoster(artifact) ? artifact : artifact with
    {
        FileName = artifact.Metadata!.GetValueOrDefault(MediaFiles.OriginalName) ?? artifact.FileName,
        ContentType = artifact.Metadata!.GetValueOrDefault(MediaFiles.OriginalType) ?? "video/mp4",
        Sha256 = artifact.Metadata![MediaFiles.OriginalSha256],
        Length = long.TryParse(artifact.Metadata!.GetValueOrDefault(MediaFiles.OriginalLength), NumberStyles.None,
            CultureInfo.InvariantCulture, out var length) ? length : 0,
    };

    /// <summary>
    /// The video behind its picture: the file that was analyzed as long as it is still the same one, otherwise the same video
    /// among the files of the chat, if possible under its own name.
    /// </summary>
    internal async Task<(string? Path, ChatArtifact? Stored)> FindVideoAsync(ChatArtifact poster, CancellationToken token)
    {
        var video = Presented(poster);
        var path = poster.Metadata?.GetValueOrDefault(MediaFiles.OriginalPath);
        if (path is not null && await IsSameVideoAsync(path, video, token).ConfigureAwait(false)) return (path, null);
        var message = await _chats.GetMessageAsync(poster.MessageId, token).ConfigureAwait(false);
        var stored = message is null ? null : (await _artifacts.ListForSessionAsync(message.SessionId, token).ConfigureAwait(false))
            .Values.SelectMany(static files => files).Where(file => string.Equals(file.Sha256, video.Sha256, StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => file.FileName != video.FileName).FirstOrDefault();
        return stored is not null ? (null, stored) : throw new InvalidOperationException(path is null
            ? "Das Video ist nicht mehr auf diesem Computer gespeichert."
            : "Das Video wurde seit der Analyse geändert, verschoben oder gelöscht: " + path);
    }

    private static async Task<bool> IsSameVideoAsync(string path, ChatArtifact video, CancellationToken token)
    {
        // Whatever a stored path says: nothing but the very video that was analyzed is opened.
        if (!Path.IsPathFullyQualified(path) || MediaFiles.KindOf(WorkspaceToolService.MediaTypeOf(path)) != "video") return false;
        try
        {
            await using var stream = File.OpenRead(path);
            return stream.Length == video.Length && string.Equals(video.Sha256,
                Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
