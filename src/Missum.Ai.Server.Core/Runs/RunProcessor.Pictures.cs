using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    /// <summary>
    /// True when the run's model looks at pictures itself: it processes images and has not failed on one in this run.
    /// Otherwise media.analyze keeps asking a vision model in a request of its own.
    /// </summary>
    private async Task<bool> SeesPicturesAsync(string runId, string modelId, CancellationToken cancellationToken)
    {
        if (_unprocessableImages.ContainsKey((runId, modelId))) return false;
        try
        {
            var status = await _modelRuntime.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            return status.ProviderReachable && status.Models.Any(model => model.Downloaded && model.SupportsVision
                && model.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        }
        catch (HttpRequestException) { return false; }
    }

    /// <summary>Whether files of the project are loaded for a step before it starts: those it looks at or draws from.</summary>
    private static bool TakesFiles(string tool) => tool is MediaFiles.ToolName or ImageToolName or VideoToolName;

    /// <summary>What the app loaded for a step; when it refused or failed, every file says why.</summary>
    private static IReadOnlyList<MediaFiles.Loaded> LoadedMedia(ClientToolResult result, IReadOnlyList<string> paths)
    {
        if (MediaFiles.ReadLoaded(result.Result) is { Count: > 0 } files) return files;
        // A single image.input call that was still open when it became a part of media.analyze.
        if (paths is [var path] && LegacyResearchContext.Text(result.Result, "uploadId") is { Length: > 0 } uploadId) return [new(path, uploadId)];
        var reason = result.Message is { Length: > 0 } message ? message
            : LegacyResearchContext.Text(result.Result, "message") is { Length: > 0 } text ? text : "Missum konnte die Datei nicht laden.";
        return [.. paths.Select(file => new MediaFiles.Loaded(file, Error: reason))];
    }

    /// <summary>
    /// Pictures the user attached belong to the message itself: a model that sees them looks at them in its first turn
    /// instead of spending a step on media.analyze. What cannot be shown keeps its line with the uploadId.
    /// </summary>
    private async Task<LmChatMessage> WithAttachedPicturesAsync(string runId, string modelId, IReadOnlyList<string>? uploadIds,
        LmChatMessage message, IReadOnlyList<LmChatMessage> messages, int contextLength, CancellationToken cancellationToken)
    {
        if (uploadIds is not { Count: > 0 } || !await SeesPicturesAsync(runId, modelId, cancellationToken).ConfigureAwait(false))
            return message;
        // Many attachments must not fill a small context before the first turn: a quarter of it is for pictures, the
        // model calls up the others with media.analyze.
        var maximum = Math.Max(1, contextLength / 4 / ConversationPictures.EstimatedTokens);
        var pictures = await _toolExecutor.PrepareAttachedPicturesAsync(uploadIds, runId, ConversationPictures.Shown(messages),
            maximum, cancellationToken).ConfigureAwait(false);
        return pictures.Count == 0 ? message : message with { Pictures = pictures };
    }

    /// <summary>The messages of a new run with the pictures the user attached to its prompt; null when there are none to show.</summary>
    private async Task<IReadOnlyList<LmChatMessage>?> AttachPromptPicturesAsync(string runId, string modelId, RunRequest request,
        IReadOnlyList<LmChatMessage> messages, int contextLength, CancellationToken cancellationToken)
    {
        // A subagent gets a written task; it loads a picture of the main run itself when its task needs one.
        if (request.Subagent is not null || request.UploadIds is not { Count: > 0 }) return null;
        var result = messages.ToList();
        var index = UserProfileContext.LatestPromptIndex(result);
        if (index < 0) return null;
        var prompt = await WithAttachedPicturesAsync(runId, modelId, request.UploadIds, result[index], messages, contextLength,
            cancellationToken).ConfigureAwait(false);
        if (ReferenceEquals(prompt, result[index])) return null;
        result[index] = prompt;
        return result;
    }
}
