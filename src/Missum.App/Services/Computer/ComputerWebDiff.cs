using System.Text.Json.Nodes;

namespace Missum.App.Services;

/// <summary>
/// What a web action changed: the model keeps the last complete page state and gets only the differences after it
/// (new, changed and vanished elements, drawings and text lines). A new document, a scrolled page or a difference
/// larger than the page itself gets the complete state instead.
/// </summary>
internal static class ComputerWebDiff
{
    /// <summary>The page state as the model sees it (without the browser's bookkeeping).</summary>
    internal static JsonObject Public(JsonObject snapshot)
    {
        var copy = snapshot.DeepClone().AsObject();
        copy.Remove("doc");
        copy.Remove("next");
        return copy;
    }

    /// <summary>The changes from <paramref name="previous"/> to <paramref name="current"/>; null when the complete state is due.</summary>
    internal static JsonObject? Changes(JsonObject previous, JsonObject current)
    {
        if (Text(previous, "doc") != Text(current, "doc") || Text(previous, "url") != Text(current, "url")
            || ScrollY(previous) != ScrollY(current))
            return null;
        var changes = new JsonObject();
        if (Text(previous, "title") != Text(current, "title")) changes["title"] = Text(current, "title");
        if (!JsonNode.DeepEquals(previous["headings"], current["headings"])) changes["headings"] = current["headings"]?.DeepClone();

        var before = Items(previous["elements"]);
        var after = Items(current["elements"]);
        var added = new JsonArray();
        var changed = new JsonArray();
        foreach (var (id, item) in after)
        {
            if (!before.TryGetValue(id, out var old)) added.Add(item.DeepClone());
            else if (!JsonNode.DeepEquals(old, item)) changed.Add(item.DeepClone());
        }
        var removed = new JsonArray(before.Keys.Where(id => !after.ContainsKey(id)).Select(static id => (JsonNode?)JsonValue.Create(id)).ToArray());
        if (added.Count > 0) changes["added"] = added;
        if (changed.Count > 0) changes["changed"] = changed;
        if (removed.Count > 0) changes["removed"] = removed;

        var shapesBefore = Shapes(previous);
        var shapesAfter = Shapes(current);
        var shapesAdded = new JsonArray(shapesAfter.Where(pair => !shapesBefore.ContainsKey(pair.Key)).Select(static pair => (JsonNode?)pair.Value.DeepClone()).ToArray());
        var shapesRemoved = new JsonArray(shapesBefore.Where(pair => !shapesAfter.ContainsKey(pair.Key)).Select(static pair => (JsonNode?)pair.Value.DeepClone()).ToArray());
        if (shapesAdded.Count > 0) changes["graphicsAdded"] = shapesAdded;
        if (shapesRemoved.Count > 0) changes["graphicsRemoved"] = shapesRemoved;

        var linesBefore = Lines(previous).ToHashSet(StringComparer.Ordinal);
        var linesAfter = Lines(current);
        var newText = Bounded(linesAfter.Where(line => !linesBefore.Contains(line)), ComputerBrowser.MaximumChangedTextCharacters);
        var gone = linesAfter.ToHashSet(StringComparer.Ordinal);
        var oldText = Bounded(linesBefore.Where(line => !gone.Contains(line)), 300);
        if (newText.Length > 0) changes["text"] = newText;
        if (oldText.Length > 0) changes["textRemoved"] = oldText;
        foreach (var name in new[] { "moreAbove", "moreBelow", "textTruncated" })
            if (!JsonNode.DeepEquals(previous[name], current[name])) changes[name] = current[name]?.DeepClone();

        // A difference that is about as large as the page itself reads better as the page.
        var full = Public(current).ToJsonString().Length;
        return changes.ToJsonString().Length * 10 > full * 7 ? null : changes;
    }

    private static string? Text(JsonObject state, string name) => state[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? ScrollY(JsonObject state) =>
        state["scroll"] is JsonObject scroll && scroll["y"] is JsonValue y && y.TryGetValue<int>(out var pixels) ? pixels : null;

    private static Dictionary<int, JsonNode> Items(JsonNode? elements)
    {
        var items = new Dictionary<int, JsonNode>();
        if (elements is not JsonArray array) return items;
        foreach (var item in array)
            if (item is JsonObject element && element["i"] is JsonValue id && id.TryGetValue<int>(out var index))
                items[index] = element;
        return items;
    }

    /// <summary>Every drawn shape, keyed by its own content (a shape that changes colour is one gone and one new).</summary>
    private static Dictionary<string, JsonNode> Shapes(JsonObject state)
    {
        var shapes = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        if (state["graphics"] is not JsonArray groups) return shapes;
        foreach (var group in groups)
            if (group is JsonObject drawing && drawing["items"] is JsonArray items)
                foreach (var item in items)
                    if (item is not null) shapes.TryAdd(item.ToJsonString(), item);
        return shapes;
    }

    private static List<string> Lines(JsonObject state) =>
        (Text(state, "text") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Bounded(IEnumerable<string> lines, int maximum)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var line in lines)
        {
            if (builder.Length + line.Length + 1 > maximum) { if (builder.Length == 0) builder.Append(line.AsSpan(0, maximum)); break; }
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(line);
        }
        return builder.ToString();
    }
}
