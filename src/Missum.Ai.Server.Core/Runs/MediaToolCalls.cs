using System.Text.RegularExpressions;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// The media.analyze calls of a conversation. Models like to name their files one by one; calls that follow each other in
/// one turn are worked off as one: all files are loaded and prepared at the same time, in one step with one result.
/// </summary>
internal static partial class MediaToolCalls
{
    private static readonly string ImageInputTransportName = ModelRuntimeClient.ToTransportToolName(WorkspaceTools.ImageInput);

    /// <summary>
    /// The former image.input is a part of media.analyze: a call of it, in an older chat or of a run in progress, means the
    /// same there.
    /// </summary>
    internal static LmToolCall Current(LmToolCall call) => !IsImageInput(call) ? call
        : new(call.Id, MediaFiles.ToolName, MediaFiles.FromImageInput(call.Arguments));

    internal static IReadOnlyList<LmToolCall> Current(IReadOnlyList<LmToolCall> calls) =>
        calls.Any(IsImageInput) ? [.. calls.Select(Current)] : calls;

    // The name of a tool that is no longer offered stays as the model wrote it.
    private static bool IsImageInput(LmToolCall call) => call.Name == WorkspaceTools.ImageInput || call.Name == ImageInputTransportName;

    /// <summary>The call at this place with the files of the media.analyze calls that directly follow it.</summary>
    internal static (LmToolCall Call, IReadOnlyList<LmToolCall> Joined) Join(IReadOnlyList<LmToolCall> calls, int index)
    {
        var first = calls[index];
        if (!NamesFiles(first)) return (first, []);
        var joined = calls.Skip(index + 1).TakeWhile(NamesFiles).ToArray();
        return joined.Length == 0 ? (first, [])
            : (first with { Arguments = MediaFiles.Merge([first.Arguments, .. joined.Select(static call => call.Arguments)]) }, joined);

        static bool NamesFiles(LmToolCall call) => call.Name == MediaFiles.ToolName && MediaFiles.Orders(call.Arguments).Count > 0;
    }

    /// <summary>The result of a call that was worked off with the one before it.</summary>
    internal static string JoinedResult(bool executed) => ToolResultJson.Serialize(new
    {
        status = executed ? "completed" : "failed",
        message = executed ? "Zusammen mit dem vorigen media.analyze-Aufruf ausgeführt: Ergebnis und Bilder aller Dateien stehen dort unter files."
            : "Zusammen mit dem vorigen media.analyze-Aufruf abgelehnt; der Grund steht dort.",
    });

    /// <summary>
    /// A conversation from before image.input became a part of media.analyze, as it reads today. Results of tools stay as
    /// they are.
    /// </summary>
    internal static LmChatMessage Present(LmChatMessage message)
    {
        if (message.ToolCalls is { } calls && Current(calls) is var current && !ReferenceEquals(current, calls))
            return message with { ToolCalls = current };
        return message is { Role: "system", Content: { } content } && Present(content) is var text && !ReferenceEquals(text, content)
            ? message with { Content = text } : message;
    }

    /// <summary>
    /// A hint of a skill or a program integration that still names image.input, with the present tool. JSON may have escaped
    /// its umlauts and arrows.
    /// </summary>
    internal static string Present(string text)
    {
        if (!text.Contains(WorkspaceTools.ImageInput, StringComparison.Ordinal)) return text;
        text = UploadHint().Replace(text, "media.analyze mit diesem imagePath und der konkreten Nutzeranforderung aufrufen");
        text = LoadHint().Replace(text, "mit media.analyze$1");
        text = WindowHint().Replace(text, "media.analyze mit window:<Titel>");
        text = CaptureHint().Replace(text, "$1media.analyze (window:<Titel>)");
        return ToolHint().Replace(text, MediaFiles.ToolName);
    }

    [GeneratedRegex(@"image\.input mit operation=file und diesem imagePath aufrufen und die erhaltene uploadId direkt an media\.analyze mit der konkreten Nutzeranforderung (?:ü|\\u00[fF][cC])bergeben")]
    private static partial Regex UploadHint();

    [GeneratedRegex(@"mit image\.input(?: \(operation=\w+\)|( \([^)]*\)))? laden(?:,| und)(?: genau diesen Upload)? mit media\.analyze")]
    private static partial Regex LoadHint();

    [GeneratedRegex(@"image\.input(?: operation=windows und capture)? mit der Fensterkennung des Editors")]
    private static partial Regex WindowHint();

    [GeneratedRegex(@"(Fensteraufnahme (?:ü|\\u00[fF][cC])ber )image\.input")]
    private static partial Regex CaptureHint();

    [GeneratedRegex(@"image\.input(?: \(operation=\w+\)|(?: mit)? operation=\w+)?(?:(?:,| und| →| \\u2192) media\.analyze)?")]
    private static partial Regex ToolHint();
}
