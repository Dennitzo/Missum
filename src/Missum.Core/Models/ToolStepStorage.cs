using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Core.Models;

/// <summary>
/// Keeps a tool step within the persisted receipt limits. Receipts below the limits (64 MiB per field)
/// are returned unchanged; only a larger one is shortened in the middle of its longest texts and marked,
/// so persisting a huge process output can never fail the run. Complete outputs stay in the run evidence.
/// </summary>
public static class ToolStepStorage
{
    public const string StorageNotice =
        "Die gespeicherte Anzeige dieses Werkzeugschritts überschreitet das Speicherlimit und wurde in der Mitte gekürzt. Die vollständige Ausgabe steht im Werkzeugbeleg.";
    private const string Marker = "\n...[Für die Speicherung gekürzt]...\n";

    public static AssistantToolStep Fit(AssistantToolStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var detail = FitText(step.Detail, AssistantToolStep.MaximumDetailCharacters);
        var input = FitJson(step.InputJson, AssistantToolStep.MaximumStructuredJsonCharacters);
        var output = FitJson(step.OutputJson, AssistantToolStep.MaximumStructuredJsonCharacters);
        return ReferenceEquals(detail, step.Detail) && ReferenceEquals(input, step.InputJson) && ReferenceEquals(output, step.OutputJson)
            ? step : step with { Detail = detail, InputJson = input, OutputJson = output };
    }

    public static string? FitText(string? text, int maximum)
    {
        if (text is null || text.Length <= maximum) return text;
        return Shorten(text, maximum);
    }

    public static string? FitJson(string? json, int maximum)
    {
        if (json is null || json.Length <= maximum) return json;
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return JsonSerializer.Serialize(new { storageTruncated = true, storageNotice = StorageNotice }); }
        if (root is null) return "null";
        var budget = maximum - 4_096;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var strings = new List<JsonValue>();
            Collect(root, strings, 0);
            var excess = json!.Length - budget;
            if (excess <= 0) return json;
            if (strings.Count == 0) break;
            // Shorten the longest texts first; JSON escaping can need another, stronger pass.
            foreach (var value in strings.OrderByDescending(static item => item.GetValue<string>().Length))
            {
                if (excess <= 0) break;
                var text = value.GetValue<string>();
                var target = Math.Max(Marker.Length + 64, text.Length - excess - Marker.Length - 64);
                if (target >= text.Length) continue;
                var shortened = Shorten(text, target);
                excess -= text.Length - shortened.Length;
                ReplaceValue(value, shortened);
            }
            if (root is JsonObject marked)
            {
                marked["truncated"] = true;
                marked["storageTruncated"] = true;
                marked["storageNotice"] = StorageNotice;
            }
            json = root.ToJsonString();
            budget -= budget / 8;
        }
        return json!.Length <= maximum ? json
            : JsonSerializer.Serialize(new { storageTruncated = true, truncated = true, storageNotice = StorageNotice });
    }

    private static void Collect(JsonNode? node, List<JsonValue> strings, int depth)
    {
        if (node is null || depth > 64) return;
        switch (node)
        {
            case JsonObject item:
                foreach (var property in item) Collect(property.Value, strings, depth + 1);
                break;
            case JsonArray array:
                foreach (var child in array) Collect(child, strings, depth + 1);
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                strings.Add(value);
                break;
        }
    }

    private static void ReplaceValue(JsonValue value, string text)
    {
        var replacement = JsonValue.Create(text);
        switch (value.Parent)
        {
            case JsonObject parent:
                parent[value.GetPropertyName()] = replacement;
                break;
            case JsonArray array:
                array[value.GetElementIndex()] = replacement;
                break;
        }
    }

    private static string Shorten(string text, int maximum)
    {
        if (text.Length <= maximum) return text;
        var keep = Math.Max(0, maximum - Marker.Length);
        var head = keep / 2;
        var tail = keep - head;
        if (head > 0 && char.IsHighSurrogate(text[head - 1])) head--;
        if (tail > 0 && char.IsLowSurrogate(text[^tail])) tail--;
        return text[..head] + Marker + text[^tail..];
    }
}
