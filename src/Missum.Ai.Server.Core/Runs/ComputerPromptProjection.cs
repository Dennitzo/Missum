using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

internal static class ComputerPromptProjection
{
    internal const string PreviousRunObservation =
        "Frühere Computer-Beobachtung aus einem vorherigen Lauf; das Bild ist nicht mehr verfügbar. Für den aktuellen Bildschirm computer.observe aufrufen.";

    /// <summary>Screenshots a run keeps in its prompt before the older ones are dropped together.</summary>
    internal const int MaximumRetainedObservations = 6;

    // Each computer frame authorizes just one action; old screenshots only show earlier states. Removing an old
    // observe exchange changes the prompt in its middle, and a hybrid model (Qwen4 and similar) can then reuse its KV
    // cache only up to its earliest checkpoint, so it would evaluate the whole context again on every step. The
    // prompt therefore only grows at its end; once more than `retain` frames of this run are in it, all but the
    // latest are dropped at once (one rebuild per `retain` steps). Actions and their outcomes always stay, and the
    // complete event journal is untouched.
    internal static IReadOnlyList<LmChatMessage> KeepLatestObservation(IReadOnlyList<LmChatMessage> messages, string runId,
        int retain = MaximumRetainedObservations) => KeepLatestObservation(messages, runId, retain, out _);

    internal static IReadOnlyList<LmChatMessage> KeepLatestObservation(IReadOnlyList<LmChatMessage> messages, string runId,
        int retain, out bool dropped)
    {
        dropped = false;
        // A continued session carries earlier runs' observations without their image: they must not
        // read as the current screen (the same rewrite every turn keeps the cached prefix stable).
        if (messages.Any(message => message.ComputerObservationId is not null && message.ComputerObservationRunId != runId))
            messages = messages.Select(message => message.ComputerObservationId is not null && message.ComputerObservationRunId != runId
                ? message with { Content = PreviousRunObservation, ComputerObservationId = null, ComputerObservationRunId = null }
                : message).ToArray();
        var observations = messages.Select((message, index) => (message, index))
            .Where(item => item.message.ComputerObservationId is not null
                && item.message.ComputerObservationRunId == runId)
            .Select(item => item.index).ToArray();
        if (observations.Length < 2 || observations.Length <= retain) return messages;
        var remove = new HashSet<int>();
        var replace = new HashSet<int>();
        foreach (var index in observations[..^1])
        {
            if (index < 2) continue;
            var receipt = messages[index - 1];
            var assistant = messages[index - 2];
            if (receipt.Role != "tool" || receipt.ToolCallId is null || assistant.Role != "assistant"
                || assistant.ToolCalls is not { Count: 1 } calls || calls[0].Id != receipt.ToolCallId) continue;
            // An observation goes as a whole; an action stays with its outcome and only loses its picture.
            if (calls[0].Name == "computer.observe") { remove.Add(index - 2); remove.Add(index - 1); remove.Add(index); }
            else if (calls[0].Name == "computer.act") replace.Add(index);
        }
        if (remove.Count == 0 && replace.Count == 0) return messages;
        dropped = true;
        return messages.Select((message, index) => replace.Contains(index)
                ? message with { Content = DroppedActionImage, ComputerObservationId = null, ComputerObservationRunId = null }
                : message)
            .Where((_, index) => !remove.Contains(index)).ToArray();
    }

    internal const string UnprocessableImage =
        "Kein Bild angehängt: Das ausgewählte Modell konnte Bilder in diesem Lauf nicht verarbeiten. Arbeite mit dem Seitenzustand "
        + "(elements, graphics, text) weiter und nenne im Ergebnis, was sich ohne Bild nicht prüfen ließ.";

    /// <summary>
    /// Removes the pictures (screenshots of this run and pictures of the conversation) after the model failed on them;
    /// false when there is none to remove.
    /// </summary>
    internal static bool TryDropImages(IReadOnlyList<LmChatMessage> messages, string runId, out IReadOnlyList<LmChatMessage> result)
    {
        static bool Has(LmChatMessage message, string run) => message.ComputerObservationId is not null && message.ComputerObservationRunId == run;
        var dropped = ConversationPictures.TryDrop(messages, out result);
        if (!messages.Any(message => Has(message, runId))) return dropped;
        result = result.Select(message => Has(message, runId)
            ? message with { Content = UnprocessableImage, ComputerObservationId = null, ComputerObservationRunId = null, ComputerImage = null }
            : message).ToArray();
        return true;
    }

    internal const string DroppedActionImage = "Älteres Bild nach einer Aktion entfernt.";

    /// <summary>Content of a web page state that gave way to a newer one.</summary>
    internal const string StalePageState =
        "{\"status\":\"completed\",\"result\":{\"surface\":\"web\",\"note\":\"Ältere Seitenansicht entfernt; es gilt der neueste Seitenzustand.\"}}";

    /// <summary>Web page results before the latest complete page state that are dropped together.</summary>
    internal const int MaximumStalePageStates = 40;

    /// <summary>
    /// Characters of such results that are dropped together even when there are fewer of them: at most this many, and
    /// never more than about a quarter of the context (three characters a token).
    /// </summary>
    internal const int MaximumStalePageCharacters = 160_000;

    internal static int StalePageCharacters(int contextTokens) =>
        Math.Clamp(contextTokens * 3 / 4, 24_000, MaximumStalePageCharacters);

    /// <summary>
    /// Both projections change the prompt in its middle, and a hybrid model then evaluates it again from the earliest
    /// change. When one of them is due, the other goes along at once (every older picture and page state), so a long
    /// run rebuilds its cache rarely and once, instead of once per projection.
    /// </summary>
    internal static IReadOnlyList<LmChatMessage> Compact(IReadOnlyList<LmChatMessage> messages, string runId, bool computerRun,
        int contextTokens)
    {
        if (messages.Any(static message => message.ComputerObservationId is not null))
        {
            messages = KeepLatestObservation(messages, runId, MaximumRetainedObservations, out var pictures);
            if (pictures && computerRun) return CompactPageStates(messages, retainCount: 0, retainCharacters: 0);
        }
        if (!computerRun) return messages;
        var pages = CompactPageStates(messages, MaximumStalePageStates, StalePageCharacters(contextTokens), out var stale);
        return stale ? KeepLatestObservation(pages, runId, retain: 1) : pages;
    }

    /// <summary>
    /// A Computer-Use web result is text: the complete page state (result.page) or the changes since the previous
    /// one (result.changes). Everything the model needs is the latest complete state and the changes after it, so the
    /// web results before it give way to a short note. Like pictures this happens a batch at a time (once enough have
    /// piled up), because changing the middle of the prompt makes a hybrid model evaluate it again from there.
    /// </summary>
    internal static IReadOnlyList<LmChatMessage> CompactPageStates(IReadOnlyList<LmChatMessage> messages,
        int retainCount = MaximumStalePageStates, int retainCharacters = MaximumStalePageCharacters) =>
        CompactPageStates(messages, retainCount, retainCharacters, out _);

    internal static IReadOnlyList<LmChatMessage> CompactPageStates(IReadOnlyList<LmChatMessage> messages,
        int retainCount, int retainCharacters, out bool dropped)
    {
        dropped = false;
        var latestFull = -1;
        var web = new List<int>();
        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index] is not { Role: "tool", Content: { } content } || content == StalePageState
                || !content.Contains("\"surface\":\"web\"", StringComparison.Ordinal)) continue;
            if (IsCompletePageState(content)) latestFull = index;
            web.Add(index);
        }
        var stale = web.Where(index => index < latestFull).ToArray();
        if (stale.Length == 0 || stale.Length < retainCount && stale.Sum(index => messages[index].Content!.Length) < retainCharacters)
            return messages;
        var copy = messages.ToArray();
        foreach (var index in stale) copy[index] = copy[index] with { Content = StalePageState };
        dropped = true;
        return copy;
    }

    private static bool IsCompletePageState(string content)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(content);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("result", out var result) && result.ValueKind == System.Text.Json.JsonValueKind.Object
                && result.TryGetProperty("page", out var page) && page.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }
}
