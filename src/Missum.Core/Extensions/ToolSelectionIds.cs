namespace Missum.Core.Extensions;

/// <summary>
/// The tools a user switched on for a session or a run, stored as one text: action IDs joined by ';' in the order
/// they were chosen. An action ID never contains ';'.
/// </summary>
public static class ToolSelectionIds
{
    public const char Separator = ';';
    public const int MaximumCount = 16;

    /// <summary>The present ID of a tool: images, videos and recordings once had an entry each, now one tool takes them all.</summary>
    public static string Current(string actionId) => actionId is BuiltInExtensionIds.Media + "/image-analysis"
        or BuiltInExtensionIds.Media + "/video-analysis" or BuiltInExtensionIds.Media + "/audio-analysis"
            ? BuiltInActionIds.MediaAnalysis : actionId;

    public static IReadOnlyList<string> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return [];
        var result = new List<string>();
        foreach (var part in stored.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Current(part) is var id && !result.Contains(id, StringComparer.Ordinal)) result.Add(id);
        return result;
    }

    /// <summary>Null for an empty selection. Every ID is validated; duplicates are dropped.</summary>
    public static string? Format(IEnumerable<string?>? actionIds)
    {
        if (actionIds is null) return null;
        var result = new List<string>();
        foreach (var actionId in actionIds)
        {
            if (string.IsNullOrWhiteSpace(actionId)) continue;
            var id = PromptActionExtensionIds.EnsureValid(Current(actionId.Trim()));
            if (!result.Contains(id, StringComparer.Ordinal)) result.Add(id);
        }
        if (result.Count > MaximumCount)
            throw new ArgumentException($"Es können höchstens {MaximumCount} Werkzeuge gleichzeitig ausgewählt werden.", nameof(actionIds));
        return result.Count == 0 ? null : string.Join(Separator, result);
    }

    public static bool Contains(string? stored, string actionId) =>
        Parse(stored).Contains(actionId, StringComparer.Ordinal);

    /// <summary>The selection after switching one tool on or off. Tools never exclude each other.</summary>
    public static IReadOnlyList<string> Toggle(IReadOnlyList<string> current, string actionId, bool enabled)
    {
        var next = current.Where(id => !string.Equals(id, actionId, StringComparison.Ordinal)).ToList();
        if (enabled) next.Add(actionId);
        return next;
    }
}
