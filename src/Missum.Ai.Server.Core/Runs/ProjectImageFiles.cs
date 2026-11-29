using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// Images generated in a run with a project folder belong to the project, in the same place everywhere:
/// assets/images/&lt;name&gt;-&lt;time&gt;.png. The name comes from the optional "name" argument of image.generate or from
/// the prompt. The path goes into the tool result (so the agent embeds exactly this file and never searches the
/// Missum cache) and into the artifact metadata "projectPath" (so Missum saves the file there).
/// </summary>
internal static class ProjectImageFiles
{
    public const string Folder = "assets/images";
    public const string MetadataKey = "projectPath";
    /// <summary>A readable file name: lower case ASCII words joined by hyphens, at most 48 characters.</summary>
    public static string Slug(string? name, string prompt) => ImageSettings.FileSlug(name, prompt);

    /// <summary>The project paths for <paramref name="count"/> images generated at <paramref name="now"/>.</summary>
    public static IReadOnlyList<string> Paths(string slug, int count, DateTimeOffset now, IReadOnlyList<string> extensions)
    {
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return [.. Enumerable.Range(0, count).Select(index =>
            $"{Folder}/{slug}-{stamp}{(count > 1 ? "-" + (index + 1).ToString(CultureInfo.InvariantCulture) : "")}{extensions[index]}")];
    }

    /// <summary>Adds the project paths to the artifacts and to the result the model reads.</summary>
    public static AgentToolExecutionResult Assign(AgentToolExecutionResult result, JsonElement arguments, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Succeeded || result.Artifacts.Count == 0) return result;
        var prompt = arguments.TryGetProperty("prompt", out var promptValue) && promptValue.ValueKind == JsonValueKind.String ? promptValue.GetString() ?? "" : "";
        var name = arguments.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
        var extensions = result.Artifacts.Select(static artifact =>
            Path.GetExtension(artifact.FileName) is { Length: > 1 } extension ? extension.ToLowerInvariant()
            : artifact.MediaType.EndsWith("jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png").ToList();
        var paths = Paths(Slug(name, prompt), result.Artifacts.Count, now, extensions);
        var artifacts = result.Artifacts.Select((artifact, index) =>
        {
            var metadata = new Dictionary<string, string>(artifact.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal)
            {
                [MetadataKey] = paths[index],
            };
            return artifact with { Metadata = metadata };
        }).ToList();
        var output = JsonNode.Parse(result.Result.GetRawText()) as JsonObject ?? new JsonObject { ["result"] = JsonNode.Parse(result.Result.GetRawText()) };
        output["projectFiles"] = new JsonArray([.. paths.Select(static path => (JsonNode?)JsonValue.Create(path))]);
        output["projectNote"] = "Missum speichert die Bilder im Projekt unter projectFiles. Binde sie mit genau diesen relativen Pfaden ein, "
            + "überschreibe sie nicht und suche sie nicht im Missum-Cache.";
        using var document = JsonDocument.Parse(output.ToJsonString());
        return result with { Result = document.RootElement.Clone(), Artifacts = artifacts };
    }
}
