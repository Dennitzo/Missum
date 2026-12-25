using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>One canonical view of the complete saved plan.</summary>
internal static class NativeWorkingPlanProjection
{
    internal sealed record Item(string Id, string Title, string Status);
    internal sealed record Snapshot(IReadOnlyList<Item> Steps, IReadOnlyList<Item> AcceptanceCriteria)
    {
        internal static Snapshot Empty { get; } = new([], []);
    }

    internal static Snapshot FromToolStep(AssistantToolStep? step)
    {
        if (step?.Tool != "coding.updatePlan") return Snapshot.Empty;
        return Read(Parse(step.OutputJson), step.Status is "failed" or "denied" or "cancelled" or "interrupted" ? default : Parse(step.InputJson));
    }

    internal static Snapshot Read(JsonElement output, JsonElement input = default)
    {
        // Requests that were not saved must never appear as saved state. Canonical lists
        // in their receipt are readable, but the proposed input is not a fallback.
        if (Property(output, "success").ValueKind == JsonValueKind.False
            || Property(output, "stored").ValueKind == JsonValueKind.False) input = default;
        return new(
            ReadItems(FirstArray(output, "storedSteps", "steps", "plan"), Property(input, "steps"), numberPhases: true),
            ReadItems(FirstArray(output, "storedAcceptanceCriteria", "acceptanceCriteria"), Property(input, "acceptanceCriteria"), numberPhases: false));
    }

    internal static bool IsSuccessfulUpdate(AssistantToolStep step)
    {
        if (step.Tool != "coding.updatePlan" || step.Status != "completed") return false;
        var output = Parse(step.OutputJson);
        return output.ValueKind == JsonValueKind.Object
            && AssistantToolStepHeaders.GetPlanReceiptKind(step.Status, output, Parse(step.InputJson)) == "update";
    }

    internal static string ReceiptKind(JsonElement step)
    {
        var output = Parse(Text(step, "outputJson"));
        var kind = AssistantToolStepHeaders.GetPlanReceiptKind(Text(step, "status"), output, Parse(Text(step, "inputJson")));
        if (kind == "failed") return kind;
        var saved = Text(Property(step, "displayHeader"), "planReceiptKind");
        return saved is "failed" or "update" or "receipt" ? saved : kind;
    }

    internal static bool OpensCurrentPlan(JsonElement step) => ReceiptKind(step) == "update";

    internal static string ReceiptTitle(JsonElement step) => ReceiptKind(step) switch
    {
        "failed" => "Arbeitsplan konnte nicht aktualisiert werden",
        "update" => Text(step, "status") is "running" or "pending" ? "Arbeitsplan wird aktualisiert" : "Arbeitsplan aktualisiert",
        _ => "Arbeitsplan",
    };

    private static List<Item> ReadItems(JsonElement primary, JsonElement fallback, bool numberPhases)
    {
        // An explicitly empty canonical array clears a list. Never replace it with a stale request.
        var items = primary.ValueKind == JsonValueKind.Array ? primary : fallback;
        if (items.ValueKind != JsonValueKind.Array) return [];
        var result = new List<Item>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            var id = Text(item, "id");
            var title = Text(item, "title");
            if (string.IsNullOrWhiteSpace(title)) title = id;
            if (string.IsNullOrWhiteSpace(title)) continue;
            if (id.Length == 0) id = title;
            if (!ids.Add(id)) continue;
            var status = Text(item, "status");
            if (numberPhases) title = PhaseTitle(title, result.Count + 1);
            result.Add(new(id, title, status is "completed" or "complete" ? "completed" : status == "in_progress" ? status : "pending"));
        }
        return result;
    }

    private static string PhaseTitle(string title, int number)
    {
        // Older plans and model-generated titles may already include numbering.
        // Normalize only the view, retaining saved IDs, titles, and evidence.
        // Require a nonempty remainder so that an unusual title is not lost.
        var content = Regex.Replace(title.Trim(), @"^(?:Phase\s+\d+(?:\s*[:)–—-]\s*|\s+))+(?=\S)", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return $"Phase {number}: {content}";
    }

    private static JsonElement FirstArray(JsonElement value, params string[] names)
    {
        foreach (var name in names)
            if (Property(value, name) is { ValueKind: JsonValueKind.Array } array) return array;
        return default;
    }

    private static JsonElement Property(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(key, out var found) ? found : default;
    private static string Text(JsonElement value, string key) => Property(value, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() ?? "" : "";
    private static JsonElement Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return default; }
    }
}
