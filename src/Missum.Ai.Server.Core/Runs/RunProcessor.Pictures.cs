using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// image.input loads a picture so that the model looks at it. A model that sees pictures gets it right with the
    /// result and saves the media.analyze step. The gateway journals that step itself: the chat shows the picture as
    /// before, and the review of an Unreal or Blender capture still finds its evidence. The stored result names the
    /// picture, so a restart does not load it twice.
    /// </summary>
    private async Task<(ClientToolResult Result, IReadOnlyList<ConversationPicture>? Pictures)> ShowInputPictureAsync(string runId,
        LmToolCall call, ClientToolResult clientResult, string operationId, string modelId, RunRequest request,
        IReadOnlyList<LmChatMessage> messages, CancellationToken cancellationToken)
    {
        if (call.Name != WorkspaceTools.ImageInput || clientResult.Status != "completed"
            || clientResult.Result.ValueKind != JsonValueKind.Object
            || !clientResult.Result.TryGetProperty("uploadId", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { Length: > 0 } uploadId) return (clientResult, null);
        var node = JsonNode.Parse(clientResult.Result.GetRawText())!.AsObject();
        if (node["directVision"] is not null)
        {
            var stored = node["picture"]?.Deserialize<ConversationPicture>(SightJson);
            node.Remove("picture");
            return (clientResult with { Result = JsonSerializer.SerializeToElement(node, SightJson) }, stored is null ? null : [stored]);
        }
        if (!await SeesPicturesAsync(runId, modelId, cancellationToken).ConfigureAwait(false)) return (clientResult, null);

        var arguments = JsonSerializer.SerializeToElement(new { uploadId }, SightJson);
        var target = CreateServerToolTarget("media.analyze", arguments);
        await _repository.AppendEventAsync(runId, RunEventTypes.ServerToolStarted,
            new { tool = "media.analyze", toolCallId = operationId, callId = operationId, target, arguments },
            cancellationToken).ConfigureAwait(false);
        var seen = await _toolExecutor.ExecuteAsync("media.analyze", arguments, runId, modelId, request.ReasoningEffort,
            request.UploadIds, request.Subagent?.RuntimeInstanceId, ConversationPictures.Shown(messages), cancellationToken).ConfigureAwait(false);
        foreach (var artifact in seen.Artifacts)
            await _repository.AppendEventAsync(runId, RunEventTypes.ArtifactCreated,
                artifact with { StepId = operationId }, cancellationToken).ConfigureAwait(false);
        await _repository.AppendEventAsync(runId, RunEventTypes.ServerToolCompleted,
            new
            {
                tool = "media.analyze", toolCallId = operationId, callId = operationId, target,
                success = seen.Succeeded, errorCode = seen.ErrorCode, errorMessage = seen.ErrorMessage, result = seen.Result,
            }, cancellationToken).ConfigureAwait(false);
        // The picture is loaded, only showing it failed: the result still names media.analyze as the next step.
        if (!seen.Succeeded) return (clientResult, null);

        node["directVision"] = true;
        node["instruction"] = seen.ModelResult is { } shown && shown.TryGetProperty("instruction", out var text) ? text.GetString()
            : AgentToolExecutor.DirectVisionAnalysis;
        if (seen.ModelResult is { } listed && listed.TryGetProperty("images", out var images) && images.GetArrayLength() > 0
            && images[0].TryGetProperty("alreadyShownAs", out var known) && known.ValueKind == JsonValueKind.String)
            node["alreadyShownAs"] = known.GetString();
        var result = clientResult with { Result = JsonSerializer.SerializeToElement(node, SightJson) };
        if (seen.Pictures is [var picture, ..]) node["picture"] = JsonSerializer.SerializeToNode(picture, SightJson);
        await _repository.ReplaceClientToolResultAsync(runId,
            clientResult with { Result = JsonSerializer.SerializeToElement(node, SightJson) }, cancellationToken).ConfigureAwait(false);
        return (result, seen.Pictures);
    }
}
