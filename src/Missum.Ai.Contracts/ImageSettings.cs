using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Contracts;

/// <summary>
/// The settings of the "Bild erstellen" tool, shared by the AI tools image.generate and image.edit:
/// Format (aspect ratio), Auflösung (longest edge), Upscale and Filter.
/// Format and Auflösung shape the generation itself; the exact format, anything beyond the 1536 px of the image
/// model, Upscale and Filter are applied by Missum when it saves the image.
/// </summary>
public sealed record ImageSettings(string? Format = null, int? Resolution = null, int? Upscale = null, string? Filter = null)
{
    public const int GenerationLimit = 1536;
    /// <summary>The longest edge Missum saves.</summary>
    public const int MaximumEdge = 8192;
    public static readonly string[] Formats = ["1:1", "4:5", "3:2", "16:9", "9:16", "3:1"];
    public static readonly int[] Resolutions = [1024, 2048, 4096];
    public static readonly int[] Upscales = [2, 4];
    /// <summary>Machine filter names with their German labels.</summary>
    public static readonly (string Id, string Label)[] Filters =
    [
        ("grayscale", "Schwarzweiß"), ("sepia", "Sepia"), ("warm", "Warm"), ("cool", "Kühl"), ("contrast", "Mehr Kontrast"), ("soft", "Weich"),
    ];

    public bool IsEmpty => Format is null && Resolution is null && Upscale is null && Filter is null;

    /// <summary>
    /// Settings that Missum applies when it saves a generated image: the exact Format (the model works in steps of
    /// 64 px), sizes beyond its limit, Upscale and Filter.
    /// </summary>
    public bool NeedsPostProcessing => Format is not null || Upscale is not null || Filter is not null || Resolution > GenerationLimit;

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
    /// 256 × 256 with format 1:1 stays a small, quick image; only resolution overrides it. An image drawn from a
    /// <paramref name="source"/> picture keeps its aspect ratio and, up to the limit, its size when the call names none.
    /// </summary>
    public static (int Width, int Height) GenerationSizeOf(JsonElement arguments, (int Width, int Height)? source = null)
    {
        int? Number(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
        var (settings, width, height) = (FromArguments(arguments), Number("width"), Number("height"));
        if (source is { Width: > 0, Height: > 0 } picture && width is null && height is null)
        {
            var edge = Math.Clamp(settings.Resolution ?? Math.Max(picture.Width, picture.Height), 1024, GenerationLimit);
            return settings.Format is null ? ClosestSize(picture.Width / (double)picture.Height, edge) : settings.GenerationSize(orderedEdge: edge);
        }
        return settings.GenerationSize(width ?? 1024, height ?? 1024, width is null && height is null ? null : Math.Max(width ?? 0, height ?? 0));
    }

    /// <summary>
    /// The largest size in steps of 64 px that hardly changes the aspect ratio; every deviation changes the framing of
    /// the source picture. Without one, the size that changes it least.
    /// </summary>
    private static (int Width, int Height) ClosestSize(double ratio, int edge)
    {
        var stretch = ratio >= 1 ? ratio : 1 / ratio;
        var (best, error) = ((Long: 0, Short: 0), double.MaxValue);
        for (var longest = edge / 64 * 64; longest >= 896; longest -= 64)
        {
            var shortest = Math.Clamp((int)Math.Round(longest / stretch / 64) * 64, 256, GenerationLimit);
            var deviation = Math.Abs(longest / (double)shortest / stretch - 1);
            if (deviation >= error) continue;
            (best, error) = ((longest, shortest), deviation);
            if (error < 0.01) break;
        }
        return ratio >= 1 ? (best.Long, best.Short) : (best.Short, best.Long);
    }

    /// <summary>The argument of image.generate that names the uploads of the pictures to change.</summary>
    public const string References = "referenceUploadIds";

    /// <summary>The argument of image.generate that orders several images at once.</summary>
    public const string Batch = "images";

    /// <summary>
    /// The single images of one image.generate call. With "images" every entry is an order of its own: settings beside
    /// the list apply to each entry that does not name them, and a prompt beside it is added to every prompt.
    /// </summary>
    public static IReadOnlyList<JsonElement> Orders(JsonElement arguments) => SplitOrders(arguments, Batch, "name");

    /// <param name="batch">The argument that lists several orders.</param>
    /// <param name="own">Arguments beside the list that belong to the call and not to its entries.</param>
    internal static IReadOnlyList<JsonElement> SplitOrders(JsonElement arguments, string batch, params string[] own)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(batch, out var images)
            || images.ValueKind != JsonValueKind.Array || images.GetArrayLength() == 0) return [arguments];
        var shared = arguments.EnumerateObject().Where(item => item.Name != batch && !own.Contains(item.Name)).ToArray();
        return [.. images.EnumerateArray().Select(image =>
        {
            var order = shared.ToDictionary(static item => item.Name, static item => item.Value, StringComparer.Ordinal);
            if (image.ValueKind != JsonValueKind.Object) return image;
            foreach (var item in image.EnumerateObject()) order[item.Name] = item.Value;
            if (Text(image, "prompt") is { Length: > 0 } own && Text(arguments, "prompt") is { Length: > 0 } common)
                order["prompt"] = JsonSerializer.SerializeToElement(own + "\n" + common);
            return JsonSerializer.SerializeToElement(order);
        })];

        static string? Text(JsonElement value, string name) =>
            value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()?.Trim() : null;
    }

    /// <summary>The largest centred area of an image with the aspect ratio of <paramref name="format"/>.</summary>
    public static (int Width, int Height) CropSize(int width, int height, string? format)
    {
        if (format is null) return (width, height);
        var ratio = Ratio(format);
        return width / (double)height > ratio
            ? ((int)Math.Round(height * ratio), height)
            : (width, (int)Math.Round(width / ratio));
    }

    /// <summary>The size after Auflösung and Upscale: Auflösung sets the longest edge, Upscale multiplies it.</summary>
    public (int Width, int Height) TargetSize(int width, int height)
    {
        double scale = 1;
        if (Resolution is { } resolution) scale = resolution / (double)Math.Max(width, height);
        if (Upscale is { } upscale) scale *= upscale;
        var longest = Math.Max(width, height) * scale;
        if (longest > MaximumEdge) scale *= MaximumEdge / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>The size of the saved file for an image generated with these settings.</summary>
    public (int Width, int Height) SavedSize(int width, int height)
    {
        if (!NeedsPostProcessing) return (width, height);
        var cropped = CropSize(width, height, Format);
        return TargetSize(cropped.Width, cropped.Height);
    }

    /// <summary>One image.generate call in a line: its name (or the start of its prompt), the size of the saved file and number of images.</summary>
    public static string DescribeOrder(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return "";
        var orders = Orders(arguments);
        if (orders.Count > 1)
        {
            var names = orders.Select(static order => order.ValueKind == JsonValueKind.Object && order.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String ? name.GetString()?.Trim() : null).Where(static name => !string.IsNullOrEmpty(name)).ToArray();
            var total = orders.Sum(static order => order.ValueKind == JsonValueKind.Object && order.TryGetProperty("count", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 1);
            return total.ToString(CultureInfo.InvariantCulture) + " Bilder" + (names.Length == 0 ? ""
                : ": " + string.Join(", ", names.Take(3)) + (names.Length > 3 ? " …" : ""));
        }
        arguments = orders[0];
        if (arguments.ValueKind != JsonValueKind.Object) return "";
        string? Text(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        int Number(string name, int fallback) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
        var title = Text("name") is { Length: > 0 } name ? name : (Text("prompt") ?? "").ReplaceLineEndings(" ");
        if (title.Length > 60) title = title[..(char.IsHighSurrogate(title[59]) ? 59 : 60)].TrimEnd() + "…";
        var count = Number("count", 1);
        var images = count > 1 ? string.Create(CultureInfo.InvariantCulture, $", {count} Bilder") : "";
        // The size of an edit follows its source picture, which the call does not describe.
        if (arguments.TryGetProperty(References, out var references) && references.ValueKind == JsonValueKind.Array && references.GetArrayLength() > 0)
            return title + ", nach Vorlage" + images;
        var generated = GenerationSizeOf(arguments);
        var (width, height) = FromArguments(arguments).SavedSize(generated.Width, generated.Height);
        return string.Create(CultureInfo.InvariantCulture, $"{title}, {width} × {height}{images}");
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

    private static readonly HashSet<string> FillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ein", "eine", "einer", "einen", "der", "die", "das", "den", "dem", "des", "und", "mit", "von", "im", "in", "auf", "für", "zu",
        "a", "an", "the", "of", "with", "and", "for", "on", "at", "to", "bild", "image", "foto", "photo",
    };

    /// <summary>A readable file name: lower case ASCII words joined by hyphens, at most 48 characters.</summary>
    public static string FileSlug(string? name, string prompt, string fallback = "bild")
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
        return slug.Length == 0 ? fallback : slug;
    }
}
