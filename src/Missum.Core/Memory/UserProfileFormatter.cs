using System.Text;

namespace Missum.Core.Memory;

/// <summary>
/// Turns the effective user memories into the lines of the compact profile that every new request
/// carries. The rendering is deterministic: the same set of entries always produces the same
/// text in the same order, which keeps the native prompt prefix cache valid. The gateway adds the
/// heading and its rules, so every byte here is a rule. This is separate from chat compression,
/// which shortens one conversation and never describes the user.
/// </summary>
public static class UserProfileFormatter
{
    /// <summary>UTF-8 bytes of rule lines; the gateway section adds its heading on top.</summary>
    public const int DefaultTokenBudget = 1_500;
    private const int SectionOverhead = 16;

    public sealed record Result(
        string Text,
        string Fingerprint,
        int EstimatedTokens,
        int TokenBudget,
        IReadOnlyList<UserMemoryEntry> Included,
        IReadOnlyList<UserMemoryEntry> ExcludedByBudget);

    /// <summary>Origin of profile entries the model derived itself with memory.notes.</summary>
    public const string InferredOrigin = "inferred";

    public static Result Build(
        IEnumerable<UserMemoryEntry> entries,
        string? projectKey = null,
        int tokenBudget = DefaultTokenBudget)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var budget = Math.Clamp(tokenBudget, 0, DefaultTokenBudget);
        var selected = Select(entries, projectKey);
        // The byte budget is a conservative bound for the local byte-fallback tokenizer.
        // Reserve space for the headings and delimiters added by the gateway.
        var used = SectionOverhead;
        var included = new List<UserMemoryEntry>();
        var excluded = new List<UserMemoryEntry>();

        // What the user said comes before what the model derived from prompts and projects ("inferred").
        foreach (var entry in selected.OrderBy(entry => entry.Origin == InferredOrigin)
                     .ThenByDescending(entry => entry.Scope == UserMemoryScopeKind.Project)
                     .ThenByDescending(entry => entry.Kind == UserMemoryKind.Correction)
                     .ThenByDescending(entry => entry.CreatedAt)
                     .ThenBy(entry => entry.Id))
        {
            var line = RenderLine(entry);
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if (used + lineBytes <= budget)
            {
                used += lineBytes;
                included.Add(entry);
                continue;
            }

            // A rule is only ever shown whole, and the budget reserves room for it: a line that
            // does not fit is dropped completely so the model never follows half an instruction.
            excluded.Add(entry);
        }

        var includedIds = included.Select(entry => entry.Id).ToHashSet();
        var ordered = selected.Where(entry => includedIds.Contains(entry.Id)).ToArray();
        var text = string.Concat(ordered.Select(RenderLine)).TrimStart('\n');
        return new Result(
            text,
            UserMemoryKey.Fingerprint(text),
            included.Count == 0 ? 0 : used,
            budget,
            ordered,
            excluded);
    }

    /// <summary>
    /// Drops duplicates and entries another one already covers, then orders by scope and age.
    /// Creation order keeps the text stable when nothing changes.
    /// </summary>
    private static List<UserMemoryEntry> Select(IEnumerable<UserMemoryEntry> entries, string? projectKey)
    {
        var effective = entries
            .Where(static entry => entry.Status == UserMemoryStatus.Active)
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Content))
            // The memory never grants rights; such a statement stays out of every profile.
            .Where(static entry => !UserMemoryPermissionGuard.SoundsLikePermission(entry.Content))
            .Where(entry => entry.Scope == UserMemoryScopeKind.Global
                || (projectKey is not null && string.Equals(entry.ProjectKey, projectKey, StringComparison.Ordinal)))
            .ToList();

        // One statement per content key. Preference goes to the row with most evidence, then to
        // the more specific scope, then to the newest revision.
        var byKey = new Dictionary<string, UserMemoryEntry>(StringComparer.Ordinal);
        foreach (var entry in effective)
        {
            if (!byKey.TryGetValue(entry.ContentKey, out var current) || IsBetter(entry, current))
            {
                byKey[entry.ContentKey] = entry;
            }
        }

        var distinct = byKey.Values.ToList();

        // A shorter rule that another active rule already states in full is folded into that one,
        // except when it names an exception: exceptions are the point of the shorter sentence.
        var covered = new List<UserMemoryEntry>();
        foreach (var entry in distinct)
        {
            if (IsException(entry.Content) || IsExplicitPreference(entry))
            {
                covered.Add(entry);
                continue;
            }

            var covering = distinct.FirstOrDefault(other =>
                other.Scope == entry.Scope && other.Kind == entry.Kind
                && !IsException(other.Content) && Refines(other.Content, entry.Content));
            if (covering is null) covered.Add(entry);
            else if (covering.EvidenceCount < entry.EvidenceCount) covered.Add(entry);
        }

        return covered
            .OrderBy(entry => entry.Scope == UserMemoryScopeKind.Project ? 0 : 1)
            .ThenBy(entry => entry.CreatedAt)
            .ThenBy(entry => entry.Id)
            .ToList();
    }

    private static bool IsBetter(UserMemoryEntry candidate, UserMemoryEntry current)
    {
        if (candidate.EvidenceCount != current.EvidenceCount) return candidate.EvidenceCount > current.EvidenceCount;
        if (candidate.Scope != current.Scope) return candidate.Scope == UserMemoryScopeKind.Project;
        if (candidate.Revision != current.Revision) return candidate.Revision > current.Revision;
        return candidate.Id.CompareTo(current.Id) < 0;
    }

    /// <summary>An entry the user named as standing behaviour; it must never be folded away.</summary>
    private static bool IsExplicitPreference(UserMemoryEntry entry)
        => entry.Kind is UserMemoryKind.Preference or UserMemoryKind.Correction && entry.EvidenceCount > 1;

    private static string RenderLine(UserMemoryEntry entry)
    {
        // No source references: they cost about 45 bytes per rule and the model never needs them.
        // The memory page shows where an entry came from.
        var scope = entry.Scope == UserMemoryScopeKind.Project
            ? "Projektvorgabe"
            : "global";
        return $"\n- [{scope}; {KindLabel(entry.Kind)}] {entry.Content}";
    }

    private static string KindLabel(UserMemoryKind kind) => kind switch
    {
        UserMemoryKind.Preference => "Arbeitsweise",
        UserMemoryKind.Instruction => "Anweisung",
        UserMemoryKind.Correction => "Korrektur",
        UserMemoryKind.ProjectRule => "Regel",
        UserMemoryKind.Fact => "Tatsache",
        _ => "Vorgabe",
    };

    private static bool IsException(string content) =>
        ContainsWord(content, "außer") || ContainsWord(content, "ausgenommen") || ContainsWord(content, "nur wenn")
        || ContainsWord(content, "except") || ContainsWord(content, "unless");

    private static bool ContainsWord(string value, string word) =>
        value.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static bool Refines(string moreDetailed, string original)
    {
        var longer = Collapse(moreDetailed);
        var shorter = Collapse(original);
        if (shorter.Length < 12 || !longer.StartsWith(shorter, StringComparison.Ordinal)) return false;
        var suffix = longer.AsSpan(shorter.Length);
        return suffix.StartsWith(" mit ", StringComparison.Ordinal) || suffix.StartsWith(" with ", StringComparison.Ordinal);
    }

    private static string Collapse(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
                continue;
            }

            // Punctuation is ignored here on purpose: "Kurze Antworten." and "kurze Antworten"
            // describe the same rule and must not appear side by side in the profile.
            if (!char.IsLetterOrDigit(character)) continue;

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString().Trim();
    }
}
