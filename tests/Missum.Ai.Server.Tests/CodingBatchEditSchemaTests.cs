using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class CodingBatchEditSchemaTests
{
    private static readonly AgentToolSpec Edit = CodingToolCatalog.CreateTools().Single(static tool => tool.Name == ClientToolNames.CodingEdit);
    private readonly AgentToolCatalog _catalog = new();

    [Fact]
    public void SingleAndAtomicBatchAreExclusiveSchemaAlternatives()
    {
        Assert.Equal(2, Edit.Schema.GetProperty("oneOf").GetArrayLength());
        Assert.False(Edit.Schema.GetProperty("properties").TryGetProperty("expectedSha256", out _));
        Assert.False(Edit.Schema.GetProperty("properties").GetProperty("edits").TryGetProperty("maxItems", out _));
        _catalog.Validate(Edit, Arguments(new { oldText = "original", newText = "changed" }));
        _catalog.Validate(Edit, Arguments(new { edits = new[] { new { oldText = "original", newText = "" }, new { oldText = "second", newText = "new" } } }));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { oldText = "a", newText = "b", edits = new[] { new { oldText = "c", newText = "d" } } })));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { oldText = "a" })));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { newText = "a" })));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { })));
    }

    [Fact]
    public void BatchRequiresStrictReplacementsWithoutCountOrCharacterLimit()
    {
        _catalog.Validate(Edit, Arguments(new { edits = Enumerable.Range(0, 500).Select(static index => new { oldText = index.ToString(System.Globalization.CultureInfo.InvariantCulture), newText = "" }).ToArray() }));
        _catalog.Validate(Edit, Arguments(new { edits = new[] { new { oldText = new string('a', 60_000), newText = new string('b', 60_000) } } }));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { edits = Array.Empty<object>() })));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { edits = new[] { new { oldText = "", newText = "b" } } })));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { edits = new[] { new { oldText = "a", newText = "b", replaceAll = true } } })));
        Assert.Throws<ArgumentException>(() => _catalog.Validate(Edit, Arguments(new { edits = new[] { new { oldText = "a" } } })));
    }

    private static JsonElement Arguments(object replacements)
    {
        var properties = JsonSerializer.SerializeToElement(replacements).EnumerateObject()
            .ToDictionary(static property => property.Name, static property => property.Value, StringComparer.Ordinal);
        properties["path"] = JsonSerializer.SerializeToElement("file.py");
        return JsonSerializer.SerializeToElement(properties);
    }
}
