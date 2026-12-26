using System.Globalization;
using System.Text.Json;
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

    public const string Note = "Missum speichert die Bilder im Projekt unter projectFiles. Binde sie mit genau diesen relativen Pfaden ein, "
        + "überschreibe sie nicht und suche sie nicht im Missum-Cache.";

    /// <summary>The project path of image <paramref name="number"/> (from 0) of an order; never one that is already in <paramref name="used"/>.</summary>
    public static string Next(JsonElement order, int number, DateTimeOffset now, ISet<string> used)
    {
        ArgumentNullException.ThrowIfNull(used);
        var name = order.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
        var several = order.TryGetProperty("count", out var count) && count.TryGetInt32(out var total) && total > 1;
        return Free($"{Folder}/{Slug(name, order.GetProperty("prompt").GetString() ?? "")}-" + Time(now)
            + (several ? "-" + (number + 1).ToString(CultureInfo.InvariantCulture) : ""), ".png", used);
    }

    internal static string Time(DateTimeOffset now) => now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    internal static string Free(string path, string extension, ISet<string> used)
    {
        var free = path;
        for (var next = 2; !used.Add(free + extension); next++) free = path + "-" + next.ToString(CultureInfo.InvariantCulture);
        return free + extension;
    }
}

/// <summary>Videos made in a run with a project folder: assets/videos/&lt;name&gt;-&lt;time&gt;.mp4, under the same rules as its images.</summary>
internal static class ProjectVideoFiles
{
    public const string Folder = "assets/videos";
    public const string Note = "Missum speichert die Videos im Projekt unter projectFile. Binde sie mit genau diesen relativen Pfaden ein, "
        + "überschreibe sie nicht und suche sie nicht im Missum-Cache.";

    public static string Slug(string? name, string prompt) => ImageSettings.FileSlug(name, prompt, "video");

    public static string Next(string? name, string prompt, DateTimeOffset now, ISet<string> used) =>
        ProjectImageFiles.Free($"{Folder}/{Slug(name, prompt)}-{ProjectImageFiles.Time(now)}", ".mp4", used);
}
