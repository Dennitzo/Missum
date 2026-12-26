using System.Globalization;
using System.Text.Json;

namespace Missum.Ai.Contracts;

/// <summary>
/// The settings of one video of the "Video erstellen" tool (video.generate): the size of the saved file, its length and
/// whether it has sound. <paramref name="Note"/> tells what was adjusted, because the tool takes every order it understands.
/// </summary>
public sealed record VideoSettings(int Width, int Height, double Seconds, bool Sound, string? Note = null)
{
    public const int FramesPerSecond = 24;
    public const double DefaultSeconds = 5;
    /// <summary>The longest video the model makes in one go; longer films are joined from several.</summary>
    public const double MaximumSeconds = 20;
    public static readonly string[] Formats = ["16:9", "9:16", "1:1", "4:5", "4:3", "21:9"];
    /// <summary>Auflösung is the shorter edge.</summary>
    public static readonly int[] Resolutions = [576, 720, 1080];
    public const int DefaultResolution = 720;

    /// <summary>The arguments of video.generate that order several videos and that join videos to one film.</summary>
    public const string Batch = "videos", Join = "join";
    /// <summary>The arguments that name the picture a video starts or ends with.</summary>
    public const string StartImage = "startImage", EndImage = "endImage";

    /// <summary>The model draws whole seconds only roughly: its videos have 8n + 1 frames.</summary>
    public int Frames => Math.Clamp((int)Math.Round(Seconds * FramesPerSecond / 8) * 8 + 1, 9, (int)MaximumSeconds * FramesPerSecond + 1);

    /// <summary>What the model draws: steps of 64 px. The saved file is scaled from it to exactly <see cref="Width"/> × <see cref="Height"/>.</summary>
    public (int Width, int Height) DrawnSize => (Step(Width), Step(Height));

    private static int Step(int edge) => Math.Max(256, (int)Math.Round(edge / 64.0, MidpointRounding.AwayFromZero) * 64);

    /// <param name="source">The size of the picture the video starts or ends with; without a format the video keeps its shape.</param>
    public static VideoSettings FromArguments(JsonElement order, (int Width, int Height)? source = null)
    {
        var notes = new List<string>();
        var ordered = Number(order, "seconds") ?? DefaultSeconds;
        var seconds = Math.Clamp(ordered, 1, MaximumSeconds);
        if (seconds != ordered)
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"Dauer {ordered:0.##} s auf {seconds:0.##} s angepasst (1 bis {MaximumSeconds:0} s je Video; längere Filme aus mehreren Videos mit join)."));
        var wanted = Number(order, "resolution") ?? DefaultResolution;
        var lines = Resolutions.MinBy(item => Math.Abs(item - wanted));
        if (lines != wanted) notes.Add(string.Create(CultureInfo.InvariantCulture, $"Auflösung {wanted:0} auf {lines} angepasst."));
        double? ratio = null;
        if (Text(order, "format") is { } format)
        {
            ratio = ParseRatio(format);
            if (ratio is null) notes.Add($"Format {format} nicht erkannt.");
        }
        ratio ??= source is { Width: > 0, Height: > 0 } picture ? picture.Width / (double)picture.Height : ParseRatio(Formats[0])!.Value;
        var shape = Math.Clamp(ratio.Value, 9 / 21.0, 21 / 9.0);
        if (Math.Abs(shape - ratio.Value) > 0.01) notes.Add("Seitenverhältnis auf 21:9 begrenzt.");
        var longer = (int)Math.Round(lines * Math.Max(shape, 1 / shape) / 2) * 2;
        var sound = !(order.ValueKind == JsonValueKind.Object && order.TryGetProperty("sound", out var value) && value.ValueKind == JsonValueKind.False);
        return new(shape >= 1 ? longer : lines, shape >= 1 ? lines : longer, seconds, sound, notes.Count == 0 ? null : string.Join(' ', notes));
    }

    /// <summary>
    /// The single videos of one video.generate call, as in <see cref="ImageSettings.Orders"/>; empty for a call that only
    /// joins existing videos.
    /// </summary>
    public static IReadOnlyList<JsonElement> Orders(JsonElement arguments)
    {
        var orders = ImageSettings.SplitOrders(arguments, Batch, "name", Join);
        return orders is [{ ValueKind: JsonValueKind.Object } only] && !only.TryGetProperty("prompt", out _) ? [] : orders;
    }

    /// <summary>The videos to join, in playing order: names of this call, project paths or upload ids. "true" means all of this call.</summary>
    public static IReadOnlyList<string> Parts(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(Join, out var join)) return [];
        if (join.ValueKind == JsonValueKind.True)
            return [.. Orders(arguments).Select(static order => Text(order, "name")).OfType<string>()];
        return join.ValueKind != JsonValueKind.Array ? []
            : [.. join.EnumerateArray().Where(static part => part.ValueKind == JsonValueKind.String).Select(static part => part.GetString()!.Trim()).Where(static part => part.Length > 0)];
    }

    /// <summary>One video.generate call in a line: its name (or the start of its prompt) with length and size, or how many videos it orders.</summary>
    public static string DescribeOrder(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return "";
        var orders = Orders(arguments);
        if (orders.Count == 1)
        {
            var order = orders[0];
            if (order.ValueKind != JsonValueKind.Object) return "";
            var title = Text(order, "name") ?? (Text(order, "prompt") ?? "").ReplaceLineEndings(" ");
            if (title.Length > 60) title = title[..(char.IsHighSurrogate(title[59]) ? 59 : 60)].TrimEnd() + "…";
            var settings = FromArguments(order);
            var length = string.Create(CultureInfo.GetCultureInfo("de-DE"), $"{title}, {settings.Seconds:0.#} s");
            // The shape of a video that starts with a picture follows this picture, which the call does not describe.
            return length + (Text(order, "format") is null && (Text(order, StartImage) ?? Text(order, EndImage)) is not null ? ", nach Startbild"
                : string.Create(CultureInfo.InvariantCulture, $", {settings.Width} × {settings.Height}"));
        }
        var names = orders.Select(static order => Text(order, "name")).OfType<string>().ToArray();
        var film = Parts(arguments).Count is var parts and > 0
            ? (Text(arguments, "name") ?? "Film") + " aus " + parts.ToString(CultureInfo.InvariantCulture) + " Videos" : null;
        if (orders.Count == 0) return film ?? "";
        return orders.Count.ToString(CultureInfo.InvariantCulture) + " Videos" + (names.Length == 0 ? ""
            : ": " + string.Join(", ", names.Take(3)) + (names.Length > 3 ? " …" : "")) + (film is null ? "" : ", dazu " + film);
    }

    /// <summary>"16:9", "16x9" or "1.78" as width / height; null when it is no aspect ratio.</summary>
    private static double? ParseRatio(string format)
    {
        var parts = format.Split(':', 'x', '/');
        var numbers = parts.Select(static part => double.TryParse(part.Trim(), CultureInfo.InvariantCulture, out var number) ? number : 0).ToArray();
        return numbers switch
        {
            [> 0 and var width, > 0 and var height] => width / height,
            [> 0 and var ratio] => ratio,
            _ => null,
        };
    }

    private static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var text)
        && text.ValueKind == JsonValueKind.String && text.GetString()?.Trim() is { Length: > 0 } found ? found : null;

    /// <summary>A number, also when it was written as text ("720p", "5 s").</summary>
    private static double? Number(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var number)) return null;
        if (number.ValueKind == JsonValueKind.Number) return number.GetDouble();
        if (number.ValueKind != JsonValueKind.String) return null;
        var digits = new string([.. number.GetString()!.Trim().Replace(',', '.').TakeWhile(static character => char.IsAsciiDigit(character) || character == '.')]);
        return double.TryParse(digits, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
}
