using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Contracts;

/// <summary>One setting group of "Bild erstellen" (labels and values are the German texts shown in Missum).</summary>
public sealed record ImageSettingOption(string Id, string Label, IReadOnlyList<string> Values);

/// <summary>
/// The settings of the "Bild erstellen" tool, shared by the "+" menu, the AI tools image.generate and image.edit
/// and the Bild button of the Design tab: Format (aspect ratio), Auflösung (longest edge), Upscale and Filter.
/// Format and Auflösung shape the generation itself; the exact format, anything beyond the 1536 px of the image
/// model, Upscale and Filter are applied by Missum when it saves the image.
/// </summary>
public sealed record ImageSettings(string? Format = null, int? Resolution = null, int? Upscale = null, string? Filter = null)
{
    public const int GenerationLimit = 1536;
    public static readonly string[] Formats = ["1:1", "4:5", "3:2", "16:9", "9:16", "3:1"];
    public static readonly int[] Resolutions = [1024, 2048, 4096];
    public static readonly int[] Upscales = [2, 4];
    /// <summary>Machine filter names with their German labels.</summary>
    public static readonly (string Id, string Label)[] Filters =
    [
        ("grayscale", "Schwarzweiß"), ("sepia", "Sepia"), ("warm", "Warm"), ("cool", "Kühl"), ("contrast", "Mehr Kontrast"), ("soft", "Weich"),
    ];

    public static IReadOnlyList<ImageSettingOption> Options { get; } =
    [
        new("upscale", "Upscale", [.. Upscales.Select(static value => value.ToString(CultureInfo.InvariantCulture) + "×")]),
        new("filter", "Filter", [.. Filters.Select(static filter => filter.Label)]),
        new("format", "Format", Formats),
        new("resolution", "Auflösung", [.. Resolutions.Select(static value => value.ToString(CultureInfo.InvariantCulture) + " px")]),
    ];

    public bool IsEmpty => Format is null && Resolution is null && Upscale is null && Filter is null;

    /// <summary>
    /// Settings that Missum applies when it saves a generated image: the exact Format (the model works in steps of
    /// 64 px), sizes beyond its limit, Upscale and Filter.
    /// </summary>
    public bool NeedsPostProcessing => Format is not null || Upscale is not null || Filter is not null || Resolution > GenerationLimit;

    /// <summary>From the German labels chosen in Missum ("16:9", "2048 px", "2×", "Sepia").</summary>
    public static ImageSettings FromChoices(IReadOnlyDictionary<string, string> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        string? Value(string id) => choices.TryGetValue(id, out var value) && value is not ("Ohne" or "Keiner" or "") ? value : null;
        return new(
            Value("format") is { } format && Formats.Contains(format) ? format : null,
            Value("resolution") is { } resolution && int.TryParse(resolution.Replace("px", "", StringComparison.Ordinal).Trim(), CultureInfo.InvariantCulture, out var pixels) && Resolutions.Contains(pixels) ? pixels : null,
            Value("upscale") is { } upscale && int.TryParse(upscale.TrimEnd('×', 'x'), CultureInfo.InvariantCulture, out var factor) && Upscales.Contains(factor) ? factor : null,
            Value("filter") is { } filter ? Filters.FirstOrDefault(item => item.Label == filter || item.Id == filter).Id : null);
    }

    /// <summary>The German labels of the chosen settings, keyed like <see cref="Options"/>.</summary>
    public IReadOnlyDictionary<string, string> Choices()
    {
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Upscale is { } upscale) choices["upscale"] = upscale.ToString(CultureInfo.InvariantCulture) + "×";
        if (Filter is { } filter) choices["filter"] = FilterLabel(filter);
        if (Format is { } format) choices["format"] = format;
        if (Resolution is { } resolution) choices["resolution"] = resolution.ToString(CultureInfo.InvariantCulture) + " px";
        return choices;
    }

    public static string FilterLabel(string id) => Filters.FirstOrDefault(item => item.Id == id).Label ?? id;

    /// <summary>From the arguments of image.generate or image.edit (format, resolution, upscale, filter).</summary>
    public static ImageSettings FromArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return new();
        string? Text(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int? Number(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
        return new(
            Text("format") is { } format && Formats.Contains(format) ? format : null,
            Number("resolution") is { } resolution && Resolutions.Contains(resolution) ? resolution : null,
            Number("upscale") is { } upscale && Upscales.Contains(upscale) ? upscale : null,
            Text("filter") is { } filter && Filters.Any(item => item.Id == filter) ? filter : null);
    }

    /// <summary>Checks the setting arguments of image.generate and image.edit; unknown values are refused.</summary>
    public static void Validate(JsonElement arguments)
    {
        if (arguments.TryGetProperty("format", out var format) && (format.ValueKind != JsonValueKind.String || !Formats.Contains(format.GetString())))
            throw new ArgumentException("format muss eines von " + string.Join(", ", Formats) + " sein.");
        if (arguments.TryGetProperty("resolution", out var resolution) && (!resolution.TryGetInt32(out var pixels) || !Resolutions.Contains(pixels)))
            throw new ArgumentException("resolution muss 1024, 2048 oder 4096 sein.");
        if (arguments.TryGetProperty("upscale", out var upscale) && (!upscale.TryGetInt32(out var factor) || !Upscales.Contains(factor)))
            throw new ArgumentException("upscale muss 2 oder 4 sein.");
        if (arguments.TryGetProperty("filter", out var filter) && (filter.ValueKind != JsonValueKind.String || Filters.All(item => item.Id != filter.GetString())))
            throw new ArgumentException("filter muss eines von " + string.Join(", ", Filters.Select(static item => item.Id)) + " sein.");
    }

    /// <summary>The aspect ratio as width / height (1 without a format).</summary>
    public static double Ratio(string? format)
    {
        if (format is null) return 1;
        var parts = format.Split(':');
        return double.Parse(parts[0], CultureInfo.InvariantCulture) / double.Parse(parts[1], CultureInfo.InvariantCulture);
    }

    /// <summary>The size the image model generates: the format, with the longest edge up to its 1536 px limit.</summary>
    public (int Width, int Height) GenerationSize(int fallbackWidth = 1024, int fallbackHeight = 1024, int? orderedEdge = null)
    {
        if (Format is null && Resolution is null) return (fallbackWidth, fallbackHeight);
        var ratio = Format is null ? (double)fallbackWidth / fallbackHeight : Ratio(Format);
        var longEdge = Math.Min(Resolution ?? orderedEdge ?? 1024, GenerationLimit);
        static int Snap(double value) => Math.Clamp((int)Math.Round(value / 64) * 64, 256, GenerationLimit);
        return ratio >= 1 ? (Snap(longEdge), Snap(longEdge / ratio)) : (Snap(longEdge * ratio), Snap(longEdge));
    }

    /// <summary>
    /// The size one image.generate call orders. A given width/height sets the longest edge also beside a format, so
    /// 256 × 256 with format 1:1 stays a small, quick image; only resolution overrides it.
    /// </summary>
    public static (int Width, int Height) GenerationSizeOf(JsonElement arguments)
    {
        int? Number(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
        var (settings, width, height) = (FromArguments(arguments), Number("width"), Number("height"));
        return settings.GenerationSize(width ?? 1024, height ?? 1024, width is null && height is null ? null : Math.Max(width ?? 0, height ?? 0));
    }

    /// <summary>One image.generate call in a line: its name (or the start of its prompt), size and number of images.</summary>
    public static string DescribeOrder(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return "";
        string? Text(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        int Number(string name, int fallback) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
        var title = Text("name") is { Length: > 0 } name ? name : (Text("prompt") ?? "").ReplaceLineEndings(" ");
        if (title.Length > 60) title = title[..(char.IsHighSurrogate(title[59]) ? 59 : 60)].TrimEnd() + "…";
        var (width, height) = GenerationSizeOf(arguments);
        var count = Number("count", 1);
        return string.Create(CultureInfo.InvariantCulture, $"{title}, {width} × {height}{(count > 1 ? $", {count} Bilder" : "")}");
    }

    /// <summary>The settings as artifact metadata, so Missum applies them when it saves the image.</summary>
    public IReadOnlyDictionary<string, string> Metadata()
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Format is { } format) metadata["imageFormat"] = format;
        if (Resolution is { } resolution) metadata["imageResolution"] = resolution.ToString(CultureInfo.InvariantCulture);
        if (Upscale is { } upscale) metadata["imageUpscale"] = upscale.ToString(CultureInfo.InvariantCulture);
        if (Filter is { } filter) metadata["imageFilter"] = filter;
        return metadata;
    }

    public static ImageSettings FromMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null) return new();
        string? Get(string key) => metadata.TryGetValue(key, out var value) ? value : null;
        int? Number(string key) => int.TryParse(Get(key), CultureInfo.InvariantCulture, out var value) ? value : null;
        return new(Get("imageFormat") is { } format && Formats.Contains(format) ? format : null,
            Number("imageResolution") is { } resolution && Resolutions.Contains(resolution) ? resolution : null,
            Number("imageUpscale") is { } upscale && Upscales.Contains(upscale) ? upscale : null,
            Get("imageFilter") is { } filter && Filters.Any(item => item.Id == filter) ? filter : null);
    }

    /// <summary>Short German description, e.g. "Format 16:9 · Auflösung 2048 px · Upscale 2× · Filter Sepia".</summary>
    public string Describe() => string.Join(" · ", new[]
    {
        Format is null ? null : "Format " + Format,
        Resolution is null ? null : "Auflösung " + Resolution.Value.ToString(CultureInfo.InvariantCulture) + " px",
        Upscale is null ? null : "Upscale " + Upscale.Value.ToString(CultureInfo.InvariantCulture) + "×",
        Filter is null ? null : "Filter " + FilterLabel(Filter),
    }.Where(static part => part is not null));

    private const string LinePrefix = "[Bild: ";

    /// <summary>The first prompt line the "+" menu adds for the chosen settings, readable in the chat.</summary>
    public string ToPromptLine() => IsEmpty ? "" : LinePrefix + Describe() + "]";

    /// <summary>Reads a leading settings line of a "Bild erstellen" prompt and returns the rest of the prompt.</summary>
    public static (ImageSettings Settings, string Prompt) FromPrompt(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var trimmed = prompt.TrimStart();
        if (!trimmed.StartsWith(LinePrefix, StringComparison.Ordinal)) return (new(), prompt);
        var end = trimmed.IndexOf(']', StringComparison.Ordinal);
        if (end < 0) return (new(), prompt);
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in trimmed[LinePrefix.Length..end].Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var space = part.IndexOf(' ', StringComparison.Ordinal);
            if (space <= 0) continue;
            var (label, value) = (part[..space], part[(space + 1)..].Trim());
            var option = Options.FirstOrDefault(item => item.Label == label);
            if (option is not null) choices[option.Id] = value;
        }
        return (FromChoices(choices), trimmed[(end + 1)..].Trim());
    }

    private static readonly HashSet<string> FillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ein", "eine", "einer", "einen", "der", "die", "das", "den", "dem", "des", "und", "mit", "von", "im", "in", "auf", "für", "zu",
        "a", "an", "the", "of", "with", "and", "for", "on", "at", "to", "bild", "image", "foto", "photo",
    };

    /// <summary>A readable file name: lower case ASCII words joined by hyphens, at most 48 characters.</summary>
    public static string FileSlug(string? name, string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var named = !string.IsNullOrWhiteSpace(name);
        var maximum = named ? 8 : 5;
        var source = named ? name! : prompt;
        var words = new List<string>();
        var word = new StringBuilder();
        void Flush()
        {
            if (word.Length == 0) return;
            var text = word.ToString();
            word.Clear();
            if (!named && FillerWords.Contains(text)) return;
            words.Add(text);
        }
        // German umlauts become two letters; other accents are dropped (é → e).
        var folded = source.ToLowerInvariant().Replace("ä", "ae", StringComparison.Ordinal).Replace("ö", "oe", StringComparison.Ordinal)
            .Replace("ü", "ue", StringComparison.Ordinal).Replace("ß", "ss", StringComparison.Ordinal).Normalize(NormalizationForm.FormD);
        foreach (var character in folded)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(character)) word.Append(character);
            else Flush();
            if (words.Count >= maximum) break;
        }
        Flush();
        var slug = string.Join('-', words.Take(maximum));
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return slug.Length == 0 ? "bild" : slug;
    }
}
