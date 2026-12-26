using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Contracts;

/// <summary>
/// The files of one media.analyze call: pictures, videos, recordings and open program windows, any number and mixed. Shared
/// by the gateway, which looks at them, and the app, which loads files of the project, captures windows and shows the step.
/// Every call that names a file is taken, also with the fields of older chats (uploadId, referenceUploadIds,
/// additionalUploadIds, detailWindows). The former image.input tool is only the app's part of such a step.
/// </summary>
public static class MediaFiles
{
    public const string ToolName = "media.analyze";
    public const string Batch = "files";
    /// <summary>The image.input operation with which the app loads files of the project for the gateway.</summary>
    public const string LoadOperation = "files";
    /// <summary>
    /// The role of the one picture that stands for an analyzed video in the chat. The video itself stays where it is; the
    /// metadata of the picture name it.
    /// </summary>
    public const string PosterRole = "poster";
    public const string OriginalName = "originalFileName";
    public const string OriginalType = "originalMediaType";
    public const string OriginalSha256 = "originalSha256";
    public const string OriginalLength = "originalLength";
    /// <summary>Where the app loaded the video from; missing for an attachment or a generated video of the chat.</summary>
    public const string OriginalPath = "originalPath";
    /// <summary>Stands before the title of an open program window that is to be looked at: "window:Rechner".</summary>
    public const string WindowPrefix = "window:";

    // What models call a file, the documented name first.
    private static readonly string[] FileNames = ["file", "path", "uploadId", "artifactId", "name"];
    private static readonly string[] Lists = [Batch, "paths", "uploadIds", "additionalUploadIds"];
    private static readonly string[] WindowNames = ["window", "windowId"];

    /// <param name="File">What the model calls it: uploadId, path in the project, name of an attachment, artifactId or window:title.</param>
    /// <param name="Prompt">The question about this file alone.</param>
    /// <param name="Start">Only from this second of a video or a recording.</param>
    /// <param name="End">Only up to this second.</param>
    /// <param name="Reference">A picture the others are compared with.</param>
    public sealed record Order(string File, string? Prompt = null, double? Start = null, double? End = null, bool Reference = false);

    /// <summary>A file of the project or a window the app loaded for the gateway, or why it could not.</summary>
    /// <param name="Path">As it was asked for.</param>
    /// <param name="ProjectPath">Where the file lies in the project, for a captured window the new picture.</param>
    /// <param name="SourcePath">Where it lies on the computer of the app.</param>
    public sealed record Loaded(string Path, string? UploadId = null, string? Error = null, string? ProjectPath = null, string? SourcePath = null);

    /// <summary>The question about all files of the call.</summary>
    public static string? Question(JsonElement arguments) => Text(arguments, "prompt") ?? Text(arguments, "question");

    public static IReadOnlyList<Order> Orders(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return [];
        var sections = Sections(arguments);
        var orders = new List<Order>();
        Add(arguments, "referenceUploadIds", reference: true);
        if (File(arguments) is { } single) AddOrder(new(single));
        foreach (var list in Lists) Add(arguments, list, reference: false);
        return [.. orders.Distinct()];

        void Add(JsonElement source, string list, bool reference)
        {
            if (!source.TryGetProperty(list, out var value)) return;
            foreach (var entry in Entries(value))
            {
                if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } name && !string.IsNullOrWhiteSpace(name))
                    AddOrder(new(name.Trim(), Reference: reference));
                else if (entry.ValueKind == JsonValueKind.Object && File(entry) is { } file)
                {
                    var (start, end) = Section(entry);
                    AddOrder(new(file, Question(entry), start, end, reference || entry.TryGetProperty("reference", out var compared)
                        && compared.ValueKind == JsonValueKind.True));
                }
            }
        }

        // A section beside the list holds for every file that names none itself.
        void AddOrder(Order order)
        {
            if (order is { Start: null, End: null, Reference: false } && sections.Count > 0)
                orders.AddRange(sections.Select(section => order with { Start = section.Start, End = section.End }));
            else orders.Add(order);
        }
    }

    /// <summary>"image", "video" or "audio"; null for a file of another kind.</summary>
    public static string? KindOf(string? mediaType) =>
        mediaType?.Split('/', 2)[0].Trim().ToLowerInvariant() is "image" or "video" or "audio" ? mediaType.Split('/', 2)[0].Trim().ToLowerInvariant() : null;

    /// <summary>Whether a name is an id of the gateway and no path of a project.</summary>
    public static bool IsId(string file) =>
        (file.StartsWith("upload-", StringComparison.Ordinal) || file.StartsWith("artifact-", StringComparison.Ordinal))
        && file.IndexOfAny(['.', '/', '\\', ' ']) < 0;

    /// <summary>The title (or id) of the window a name stands for; null for a file. An empty one asks which windows are open.</summary>
    public static string? WindowOf(string file) =>
        file.StartsWith(WindowPrefix, StringComparison.OrdinalIgnoreCase) ? file[WindowPrefix.Length..].Trim() : null;

    /// <summary>The name of a file or window as people read it.</summary>
    public static string Describe(string file) => WindowOf(file) switch { null => file, "" => "offene Fenster", var title => $"Fenster „{title}“" };

    /// <summary>What a call of the former image.input tool means as a media.analyze call.</summary>
    public static JsonElement FromImageInput(JsonElement arguments)
    {
        var files = Orders(arguments).Select(static order => order.File).ToArray();
        if (files.Length == 0 && Text(arguments, "operation") == "windows") files = [WindowPrefix];
        return JsonSerializer.SerializeToElement(new { files = files.Select(static file => new { file }) });
    }

    /// <summary>One call for several: all their files, each with the question of its own call.</summary>
    public static JsonElement Merge(IReadOnlyList<JsonElement> calls)
    {
        var questions = calls.Select(Question).Distinct(StringComparer.Ordinal).ToArray();
        var common = questions is [var same] ? same : null;
        var merged = new JsonObject();
        if (common is not null) merged["prompt"] = common;
        merged[Batch] = new JsonArray([.. calls.SelectMany(call => Orders(call).Select(order =>
        {
            var file = new JsonObject { ["file"] = order.File };
            var question = string.Join(' ', new[] { common is null ? Question(call) : null, order.Prompt }.OfType<string>());
            if (question.Length > 0) file["prompt"] = question;
            if (order.Start is { } start) file["start"] = start;
            if (order.End is { } end) file["end"] = end;
            if (order.Reference) file["reference"] = true;
            return (JsonNode)file;
        }))]);
        return JsonSerializer.SerializeToElement(merged);
    }

    /// <summary>The image.input call that loads these files of the project.</summary>
    public static JsonElement LoadArguments(IReadOnlyList<string> paths) =>
        JsonSerializer.SerializeToElement(new { operation = LoadOperation, paths });

    /// <summary>What the app answered to <see cref="LoadArguments"/>.</summary>
    public static IReadOnlyList<Loaded> ReadLoaded(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty(Batch, out var files) && files.ValueKind == JsonValueKind.Array
            ? [.. files.EnumerateArray().Where(static file => Text(file, "path") is not null)
                .Select(static file => new Loaded(Text(file, "path")!, Text(file, "uploadId"), Text(file, "error"), Text(file, "projectPath"),
                    Text(file, "sourcePath")))]
            : [];

    /// <summary>A moment as people read it: tenths of a second in a short recording, otherwise 1:05 or 1:02:05.</summary>
    /// <param name="end">The end of what the moment belongs to; it decides about the form.</param>
    public static string Clock(double seconds, double end)
    {
        if (end < 60) return seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        var time = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes}:{time.Seconds:00}";
    }

    private static string? File(JsonElement value) =>
        FileNames.Select(name => Text(value, name)).FirstOrDefault(static file => file is not null)
        ?? (WindowNames.Select(name => Text(value, name)).FirstOrDefault(static window => window is not null) is { } title
            ? WindowOf(title) is null ? WindowPrefix + title : title : null);

    // Small models sometimes write a list as text, or a single entry without a list.
    private static JsonElement[] Entries(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString()!.TrimStart().StartsWith('['))
        {
            try { value = JsonSerializer.Deserialize<JsonElement>(value.GetString()!); }
            catch (JsonException) { }
        }
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : [value];
    }

    private static List<(double? Start, double? End)> Sections(JsonElement arguments)
    {
        var sections = new List<(double? Start, double? End)>();
        if (arguments.TryGetProperty("detailWindows", out var windows))
            sections.AddRange(Entries(windows).Where(static window => window.ValueKind == JsonValueKind.Object).Select(Section));
        sections.Add(Section(arguments));
        sections.RemoveAll(static section => section is (null, null));
        return sections;
    }

    private static (double? Start, double? End) Section(JsonElement value)
    {
        var (start, end) = (Seconds(value, "start"), Seconds(value, "end"));
        if (end is null or 0) return (start, null);
        return start > end ? (end, start) : start == end ? (start, null) : (start, end);
    }

    /// <summary>Seconds as a number or as text: 12.5, "12,5 s", "1:05" or "1:02:05".</summary>
    private static double? Seconds(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var time)) return null;
        double seconds;
        if (time.ValueKind == JsonValueKind.Number) seconds = time.GetDouble();
        else if (time.ValueKind == JsonValueKind.String)
        {
            seconds = 0;
            foreach (var part in time.GetString()!.Trim().TrimEnd('s', ' ').Replace(',', '.').Split(':'))
            {
                if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return null;
                seconds = seconds * 60 + number;
            }
        }
        else return null;
        return double.IsFinite(seconds) && seconds >= 0 ? seconds : null;
    }

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(text.GetString()) ? text.GetString()!.Trim() : null;
}
