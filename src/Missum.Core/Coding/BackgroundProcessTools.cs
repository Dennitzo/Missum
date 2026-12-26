using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Core.Coding;

/// <summary>
/// Client tools whose local process can outlive the gateway's synchronous wait. The gateway detaches them
/// as background processes; the app keeps uploading heartbeats and honours stop requests for all of them.
/// </summary>
public static class BackgroundProcessTools
{
    /// <summary>Live progress snapshots keep at most this many characters per stream (the gateway's tail limit).</summary>
    public const int MaximumProgressStreamCharacters = 65_536;

    /// <summary>Progress (and with it the gateway heartbeat) is uploaded at least this often.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);

    /// <summary>Not a process of this PC: the gateway draws the images while the calling agent waits.</summary>
    public const string ImageTool = "image.generate";

    /// <summary>As <see cref="ImageTool"/>, for videos.</summary>
    public const string VideoTool = "video.generate";

    public static readonly FrozenSet<string> Names = new[]
    {
        ClientToolNames.CodingCommand,
        ClientToolNames.MathFormalProof,
        ClientToolNames.MathSymbolic,
        ClientToolNames.MathNumeric,
        ClientToolNames.MathSmt,
        ClientToolNames.ResearchCodeExecute,
        ClientToolNames.ResearchCodeTest,
        ClientToolNames.ResearchCodeBenchmark,
        ClientToolNames.SciencePublicationBuild,
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsDetachable(string? tool) => tool is not null && Names.Contains(tool);

    /// <summary>Readable German name of a background process tool.</summary>
    public static string Label(string tool) => tool switch
    {
        ClientToolNames.CodingCommand => "Befehl",
        ClientToolNames.MathFormalProof => "Lean-Beweis prüfen",
        ClientToolNames.MathSymbolic => "Symbolische Rechnung",
        ClientToolNames.MathNumeric => "Numerische Rechnung",
        ClientToolNames.MathSmt => "SMT-Prüfung",
        ClientToolNames.ResearchCodeExecute => "Python-Analyse ausführen",
        ClientToolNames.ResearchCodeTest => "Berechnung prüfen",
        ClientToolNames.ResearchCodeBenchmark => "Berechnung vergleichen",
        ClientToolNames.SciencePublicationBuild => "Publikation erzeugen",
        _ => tool,
    };

    /// <summary>The last <paramref name="maximum"/> characters, never starting inside a surrogate pair.</summary>
    public static string Tail(string text, int maximum = MaximumProgressStreamCharacters)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maximum) return text;
        var start = text.Length - maximum;
        if (char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    /// <summary>
    /// A readable command line: executable and arguments separated by spaces. Arguments that are empty or
    /// contain whitespace or quotes are quoted; control characters are shown as escapes.
    /// </summary>
    public static string FormatCommandLine(string? executable, IEnumerable<string>? arguments)
    {
        var line = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(executable)) line.Append(QuoteArgument(executable));
        foreach (var argument in arguments ?? [])
        {
            if (line.Length > 0) line.Append(' ');
            line.Append(QuoteArgument(argument));
        }
        return line.ToString();
    }

    /// <summary>Command line of a command-shaped tool input (executable plus arguments array, or a command string).</summary>
    public static string FormatCommandLine(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return "";
        var executable = input.TryGetProperty("executable", out var program) && program.ValueKind == JsonValueKind.String
            ? program.GetString() : null;
        var arguments = input.TryGetProperty("arguments", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(static value => value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString()).ToArray()
            : null;
        if (!string.IsNullOrWhiteSpace(executable) || arguments is { Length: > 0 }) return FormatCommandLine(executable, arguments);
        return input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String ? command.GetString() ?? "" : "";
    }

    public static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var escaped = new StringBuilder(argument.Length + 2);
        var quote = argument.Length == 0;
        foreach (var character in argument)
        {
            if (char.IsWhiteSpace(character) && character is not ('\r' or '\n' or '\t')) quote = true;
            switch (character)
            {
                case '"':
                    quote = true;
                    escaped.Append("\\\"");
                    break;
                case '\n': escaped.Append("\\n"); quote = true; break;
                case '\r': escaped.Append("\\r"); quote = true; break;
                case '\t': escaped.Append("\\t"); quote = true; break;
                default:
                    if (char.IsControl(character))
                        escaped.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else escaped.Append(character);
                    break;
            }
        }
        return quote ? "\"" + escaped + "\"" : escaped.ToString();
    }

    /// <summary>Compact readable duration: 850 ms, 4,2 s, 3:12 min, 1:02:03 h.</summary>
    public static string FormatDuration(long milliseconds, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (milliseconds < 0) milliseconds = 0;
        if (milliseconds < 1_000) return milliseconds.ToString(culture) + " ms";
        if (milliseconds < 60_000) return (milliseconds / 1_000d).ToString("0.0", culture) + " s";
        return FormatClock(TimeSpan.FromMilliseconds(milliseconds)) + (milliseconds < 3_600_000 ? " min" : " h");
    }

    /// <summary>Elapsed wall time as m:ss or h:mm:ss.</summary>
    public static string FormatClock(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var hours = (long)elapsed.TotalHours;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{elapsed.Minutes}:{elapsed.Seconds:00}");
    }

    /// <summary>Second line of a running process row, e.g. "läuft seit 3:12".</summary>
    public static string RunningSince(DateTimeOffset? startedAt, DateTimeOffset now) =>
        startedAt is { } started ? "läuft seit " + FormatClock(now - started) : "läuft …";
}
