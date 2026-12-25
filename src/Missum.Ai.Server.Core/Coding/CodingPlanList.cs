using System.Globalization;
using System.Text;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>What a plan update stored; <see cref="Notes"/> are the adjustments and open points for the model.</summary>
internal sealed record CodingPlanUpdate(CodingWorkingState State, bool Changed, bool Initial, CodingPlanInput Input,
    IReadOnlyCollection<string> StepIds, IReadOnlyCollection<string> CriterionIds, IReadOnlyList<string> Notes);

/// <summary>
/// One list of the plan (steps or acceptance criteria) while an update is merged into it. Entries that are not sent stay,
/// and every sent entry finds its place: a stored one through its id, a new one with an id and title of its own.
/// </summary>
internal sealed class CodingPlanList(IReadOnlyList<CodingPlanItem> stored, bool criteria)
{
    /// <summary>Room for long tasks; beyond it the oldest completed entries leave the plan.</summary>
    internal const int MaximumItems = 64;
    private readonly List<CodingPlanItem> _items = [.. stored];
    private readonly HashSet<string> _touched = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _statuses = new(StringComparer.Ordinal);

    internal IReadOnlyList<CodingPlanItem> Items => _items;
    /// <summary>The ids of the entries this update sent.</summary>
    internal IReadOnlyCollection<string> Touched => _touched;
    /// <summary>The statuses this update sent.</summary>
    internal IReadOnlyDictionary<string, string> Statuses => _statuses;
    private string Name => criteria ? "acceptanceCriteria" : "steps";

    internal void Merge(IReadOnlyList<PlanEntryInput> entries, CodingPlanList other, List<string> notes)
    {
        foreach (var entry in entries)
        {
            var index = entry.Id is { } id ? _items.FindIndex(item => item.Id == id)
                : _items.FindIndex(item => SameText(item.Title, entry.Title!) || item.Id == entry.Title);
            if (index < 0 && entry.Id is not null && other.Owns(entry))
            {
                // What the same call says in the right list counts more.
                var answered = other._touched.Contains(entry.Id);
                if (!answered) other.Update(other._items.FindIndex(item => item.Id == entry.Id), entry);
                notes.Add($"„{entry.Id}“ gehört zu {other.Name}" + (answered ? "; dort gilt der Eintrag aus diesem Aufruf." : " und ist dort aktualisiert."));
                continue;
            }
            if (index < 0 && entry.Id is not null && Locate(entry.Id) is { } known) index = _items.FindIndex(item => item.Id == known);
            if (index < 0) Add(entry.Id ?? FreeId(criteria ? "a" : "p", "", _items.Count + 1), entry.Title ?? "", entry.Status);
            else if (entry is { Id: { } reused, Title: { } title } && _touched.Contains(_items[index].Id)
                && _items[index].Title.Length > 0 && !SameText(_items[index].Title, title))
            {
                // One id for two different titles in the same call means two entries.
                if (_items.FindIndex(item => SameText(item.Title, title)) is var same and >= 0) { Update(same, entry); continue; }
                var free = FreeId(reused, "-", 2);
                notes.Add($"{Name}: Die id „{reused}“ kam zweimal mit verschiedenen Titeln; „{CodingPlanInput.Cut(title, 80)}“ ist als „{free}“ gespeichert.");
                Add(free, title, entry.Status);
            }
            else Update(index, entry);
        }
    }

    /// <summary>
    /// Finds a title for new entries sent without one: the id if it is a text, the question of a Science stage, nextStep for
    /// the step that is worked on next, otherwise a plain „Phase 3“. A pending entry without any text says nothing yet.
    /// </summary>
    internal void CompleteTitles(CodingPlanInput input, List<string> notes)
    {
        var next = _items.FirstOrDefault(static item => item.Status == "in_progress") ?? _items.FirstOrDefault(static item => item.Status == "pending");
        var unnamed = new List<string>();
        var missing = new List<string>();
        for (var index = 0; index < _items.Count; index++)
        {
            var item = _items[index];
            if (item.Title.Length > 0) continue;
            var title = item.Id.Any(char.IsWhiteSpace) ? item.Id : criteria ? null
                : input.Stages?.FirstOrDefault(stage => stage.Id == item.Id)?.Question
                    ?? (ReferenceEquals(item, next) && input.NextStep is { } work ? CodingPlanInput.Cut(work.Split('\n')[0].Trim(), 200) : null);
            if (title is null && item.Status == "pending") { missing.Add(item.Id); continue; }
            if (title is null) unnamed.Add(item.Id);
            _items[index] = item with { Title = CodingPlanInput.Cut(title ?? Placeholder(item.Id), CodingPlanInput.MaximumTitle) };
        }
        if (!criteria && missing.Count > 0 && missing.Count == _items.Count)
        {
            // A plan with one unnamed step is more useful than no plan.
            _items[0] = _items[0] with { Title = Placeholder(missing[0]) };
            unnamed.Add(missing[0]);
            missing.RemoveAt(0);
        }
        foreach (var id in missing) Remove(id);
        if (unnamed.Count > 0) notes.Add($"{Name}: Ohne Titel gespeichert: {string.Join(", ", unnamed)}. Sende dafür id und title nach.");
        if (missing.Count > 0) notes.Add($"{Name}: Noch nicht im Plan, weil der Titel fehlt: {string.Join(", ", missing)}. Sende diese Einträge mit id und title.");
    }

    internal void Bound(List<string> notes)
    {
        var removed = new List<string>();
        while (_items.Count > MaximumItems && _items.FirstOrDefault(static item => item.Status == "completed") is { } oldest)
        {
            removed.Add(oldest.Id);
            Remove(oldest.Id);
        }
        if (removed.Count > 0)
            notes.Add($"{Name}: Der Plan zeigt höchstens {MaximumItems} Einträge; die ältesten abgeschlossenen sind entfernt: {string.Join(", ", removed)}.");
    }

    internal void Add(string id, string title, string? status)
    {
        _items.Add(new(id, title, status ?? "pending"));
        Touch(id, status);
    }

    internal string? Status(string id) => _items.FirstOrDefault(item => item.Id == id)?.Status;

    internal void SetStatus(string id, string status)
    {
        var index = _items.FindIndex(item => item.Id == id);
        if (index >= 0) _items[index] = _items[index] with { Status = status };
    }

    /// <summary>The stored id a model means: the same one, or the only one that differs just in case or separators.</summary>
    internal string? Locate(string id)
    {
        if (_items.Any(item => item.Id == id)) return id;
        var loose = Loose(id);
        var matches = loose.Length == 0 ? [] : _items.Where(item => Loose(item.Id) == loose).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }

    /// <summary>A sent entry without a new title that names a stored entry of this list by its exact id.</summary>
    private bool Owns(PlanEntryInput entry) => stored.FirstOrDefault(item => item.Id == entry.Id) is { } own
        && (entry.Title is null || SameText(own.Title, entry.Title));

    private void Update(int index, PlanEntryInput entry)
    {
        var item = _items[index];
        // Acceptance criteria keep their original title; only their status changes. A resent title is not compared:
        // models rewrite typography (' → ′, quotes, umlauts).
        var title = entry.Title is null || criteria && item.Title.Length > 0 && item.Title != Placeholder(item.Id) ? item.Title : entry.Title;
        _items[index] = item with { Title = title, Status = entry.Status ?? item.Status };
        Touch(item.Id, entry.Status);
    }

    private void Touch(string id, string? status)
    {
        _touched.Add(id);
        if (status is not null) _statuses[id] = status;
    }

    private void Remove(string id)
    {
        _items.RemoveAll(item => item.Id == id);
        _touched.Remove(id);
        _statuses.Remove(id);
    }

    private string FreeId(string id, string separator, int number)
    {
        if (id.Length > 72) id = id[..72];
        while (_items.Any(item => item.Id == id + separator + number)) number++;
        return id + separator + number.ToString(CultureInfo.InvariantCulture);
    }

    private string Placeholder(string id)
    {
        var start = id.Length;
        while (start > 0 && char.IsAsciiDigit(id[start - 1])) start--;
        return id.Length - start is 0 or > 3 ? id : (criteria ? "Kriterium " : "Phase ") + int.Parse(id.AsSpan(start), CultureInfo.InvariantCulture);
    }

    private static bool SameText(string left, string right) => string.Equals(
        string.Join(' ', left.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
        string.Join(' ', right.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), StringComparison.OrdinalIgnoreCase);

    private static string Loose(string id)
    {
        var result = new StringBuilder(id.Length);
        for (var index = 0; index < id.Length; index++)
        {
            if (id[index] is '-' or '_' || char.IsWhiteSpace(id[index]))
            {
                // „1-1“ is not „11“.
                if (result.Length > 0 && char.IsDigit(result[^1]) && index + 1 < id.Length && char.IsDigit(id[index + 1])) result.Append('-');
                continue;
            }
            result.Append(char.ToLowerInvariant(id[index]));
        }
        return result.ToString();
    }
}
