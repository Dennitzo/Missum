using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Missum.Ai.Server.Core.Runs;

internal sealed record GeneralSessionContextSnapshot(AgentRunCheckpoint Checkpoint, RunRequest Request, string VisibleResponse,
    bool WasInterrupted = false, string? SourceRunId = null);

internal static class GeneralSessionContext
{
    internal static bool TryContinue(GeneralSessionContextSnapshot previous, RunRequest request,
        IReadOnlyList<LmChatMessage> initial, out IReadOnlyList<LmChatMessage> messages)
    {
        messages = initial;
        if (!previous.Checkpoint.PreserveSessionPromptPrefix
            || (!previous.WasInterrupted && (previous.Checkpoint.ActiveToolCalls is { Count: > 0 }
                || previous.Checkpoint.PendingProposalId is not null || string.IsNullOrWhiteSpace(previous.VisibleResponse)))
            || request.Mode == RunMode.Coding || previous.Request.Mode == RunMode.Coding
            || string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId != previous.Request.SessionId
            || !SameScope(previous.Request, request)) return false;

        // The client's visible conversation is authoritative. Edited, deleted,
        // compacted or branched history must not silently regain older messages.
        var historical = RunProcessor.CreateInitialMessages(previous.Request, "general", [])
            .Where(message => message.Role != "system").ToArray();
        var current = initial.Where(message => message.Role != "system").ToArray();
        // Stop during reasoning can leave no visible assistant message at all.
        // Do not invent one, and never recover hidden history over a user edit.
        var hasResponse = !string.IsNullOrWhiteSpace(previous.VisibleResponse);
        if (!MatchesVisibleHistory(previous, WithoutUploadLines(historical), WithoutUploadLines(current), hasResponse)) return false;

        var saved = previous.Checkpoint.Messages;
        if (saved.Count == 0 || (!previous.WasInterrupted
            && (saved[^1].Role != "assistant" || saved[^1].ToolCalls is { Count: > 0 }))) return false;
        // This is an already evaluated branch. Its exact policy ordering is part
        // of the native token prefix, including when the current policy builder
        // would produce equivalent sections in a different order.
        var continued = UserProfileContext.Refresh(saved.TakeWhile(message => message.Role == "system").ToArray(),
            UserProfileContext.LeadingMessage(initial)).ToList();
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in saved.SkipWhile(message => message.Role == "system"))
        {
            continued.Add(message);
            foreach (var call in message.ToolCalls ?? []) pending.Add(call.Id);
            if (message.Role == "tool" && message.ToolCallId is { } id) pending.Remove(id);
        }
        ClosePending();
        continued.Add(current[^1]);
        messages = continued;
        return true;

        void ClosePending()
        {
            foreach (var id in pending)
                continued.Add(new LmChatMessage("tool", "{\"status\":\"interrupted\",\"outcomeUnknown\":true,\"message\":\"Historischer Aufruf ohne gespeichertes Ergebnis; Zustand prüfen, nicht automatisch erneut ausführen.\"}", ToolCallId: id));
            pending.Clear();
        }
    }

    /// <summary>
    /// The client's visible history is text only, while the message that came with an attachment also names its upload.
    /// The saved conversation keeps both, including the pictures, so only the comparison leaves these lines out.
    /// </summary>
    private static LmChatMessage[] WithoutUploadLines(LmChatMessage[] messages) =>
        messages.Select(static message => message is { Role: "user", Content: { } content }
            ? message with { Content = UploadLine.Replace(content, string.Empty) } : message).ToArray();

    private static readonly Regex UploadLine = new(@"(?:^|\r?\n)\[Temporärer Upload: [^\r\n]*\](?=\r?\n|$)", RegexOptions.CultureInvariant);

    private static bool MatchesVisibleHistory(GeneralSessionContextSnapshot previous,
        LmChatMessage[] historical, LmChatMessage[] current, bool hasResponse)
    {
        if (current.Length == historical.Length + (hasResponse ? 2 : 1)
            && current[^1].Role == "user"
            && (!hasResponse || current[^2].Role == "assistant" && current[^2].Content == previous.VisibleResponse))
            return historical.Select((message, index) => message.Role == current[index].Role
                && message.Content == current[index].Content).All(static same => same);

        // Repeated "Fortsetzen" keeps one visible assistant anchor and one
        // unchanged continuation instruction. Its published text grows inside
        // that anchor; it does not add two visible conversation messages.
        if (!previous.WasInterrupted || historical.Length < 2 || current.Length != historical.Length
            || historical[^1].Role != "user" || current[^1].Role != "user"
            || historical[^1].Content != current[^1].Content
            || historical[^2].Role != "assistant" || current[^2].Role != "assistant") return false;
        for (var index = 0; index < historical.Length - 2; index++)
            if (historical[index].Role != current[index].Role || historical[index].Content != current[index].Content) return false;

        var retained = historical[^2].Content ?? string.Empty;
        if (!hasResponse) return current[^2].Content == retained;
        // Both exact transport concatenation and the client's two-newline
        // separator are known renderings. Never accept arbitrary prefix edits.
        return current[^2].Content == retained + previous.VisibleResponse
            || retained.Length > 0 && !retained.EndsWith("\n\n", StringComparison.Ordinal)
                && current[^2].Content == retained + "\n\n" + previous.VisibleResponse;
    }

    private static bool SameScope(RunRequest previous, RunRequest current) =>
        (previous.ConversationProfile ?? ConversationProfile.General) == (current.ConversationProfile ?? ConversationProfile.General)
        && previous.SessionContext?.PreparedByAi != true && current.SessionContext?.PreparedByAi != true
        && Same(previous.DocumentContext, current.DocumentContext)
        // Attachments belong to the message they came with, not to the session: the next message has none or others.
        && Same(previous.ArtifactIds, current.ArtifactIds)
        && Same(previous.AllowedServerTools, current.AllowedServerTools)
        && Same(previous.ClientCapabilities, current.ClientCapabilities)
        && Same(previous.ClientTools, current.ClientTools);

    private static bool Same<T>(T previous, T current) => JsonSerializer.Serialize(previous) == JsonSerializer.Serialize(current);
}
