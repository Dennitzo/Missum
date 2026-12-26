using System.Globalization;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Shows a run of Computer-Use steps (computer.observe and computer.act, with the model's comments between them) as one
/// chat receipt that counts the actions while they happen. The individual steps stay durable; the receipt is made from
/// their headers, in the main chat as well as in a subagent's tab.
/// </summary>
internal static class ComputerStepBundling
{
    internal const string GroupTool = "computer.session";
    private const string GroupPrefix = "computer-group:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Whether this id names a receipt of this projection and not a stored step.</summary>
    internal static bool IsGroup(string stepId) => stepId.StartsWith(GroupPrefix, StringComparison.Ordinal);

    /// <summary>Content offset after the last bundled step; text before it belongs to the group.</summary>
    internal static int? ContentEnd(JsonElement step) =>
        step.ValueKind == JsonValueKind.Object && step.TryGetProperty("contentEnd", out var end)
            && end.ValueKind == JsonValueKind.Number && end.TryGetInt32(out var value) ? value : null;

    internal static IEnumerable<JsonElement> Bundle(IEnumerable<JsonElement> steps, string content)
    {
        var run = new List<JsonElement>();
        // Thoughts after a computer step belong to the receipt once another computer step follows them.
        var thoughts = new List<JsonElement>();
        foreach (var step in steps)
        {
            var tool = Text(step, "tool");
            if (ComputerUseTools.Contains(tool))
            {
                run.AddRange(thoughts);
                thoughts.Clear();
                run.Add(step);
                continue;
            }
            if (run.Count > 0 && tool is "assistant.reasoning" or "assistant.progress" or "assistant.narration")
            {
                thoughts.Add(step);
                continue;
            }
            foreach (var item in Finish()) yield return item;
            yield return step;
        }
        foreach (var item in Finish()) yield return item;

        JsonElement[] Finish()
        {
            JsonElement[] finished = run.Count == 0 ? [] : [Group(run, content), .. thoughts];
            run.Clear();
            thoughts.Clear();
            return finished;
        }
    }

    private static JsonElement Group(List<JsonElement> run, string content)
    {
        var detail = new StringBuilder();
        int? start = null;
        var end = 0;
        var number = 0;
        var actions = 0;
        var error = "";
        foreach (var entry in run)
        {
            if (!ComputerUseTools.Contains(Text(entry, "tool")))
            {
                // Reasoning carries its text only while "Denkprozess anzeigen" is on.
                Comment(Text(entry, "detail"));
                continue;
            }
            if (Offset(entry, content.Length) is { } at)
            {
                // What the model wrote between the previous step and this one.
                if (start is not null && at > end) Comment(content[end..at]);
                start ??= at;
                end = Math.Max(end, at);
            }
            var header = Header(entry);
            actions += header.ComputerActions ?? 1;
            detail.Append(CultureInfo.InvariantCulture, $"{++number}. **{header.Summary}**");
            error = header.ComputerError ?? "";
            detail.Append(Text(entry, "status") switch
            {
                "failed" or "denied" => " · fehlgeschlagen" + (error.Length > 0 ? ": " + error : ""),
                "cancelled" or "interrupted" => " · abgebrochen",
                _ => "",
            }).AppendLine();
        }
        var last = run[^1];
        return JsonSerializer.SerializeToElement(new
        {
            id = GroupPrefix + Text(run[0], "id"),
            tool = GroupTool,
            status = run.Any(step => ComputerUseTools.Contains(Text(step, "tool")) && Text(step, "status") is "running" or "pending") ? "running"
                : Text(last, "status") is { Length: > 0 } status ? status : "completed",
            // A run that only found the computer in use names no actions, just the reason.
            label = actions switch
            {
                0 => "Computer-Use",
                1 => NativeText.Select("Computer-Use · 1 Aktion", "Computer Use · 1 action"),
                _ => NativeText.Format("Computer-Use · {0} Aktionen", "Computer Use · {0} actions", actions),
            },
            summary = OneLine(error, 100),
            detail = detail.ToString().TrimEnd(),
            contentOffset = start ?? 0,
            contentEnd = end,
            updatedAt = Text(last, "updatedAt"),
        }, Json);

        void Comment(string text)
        {
            if (OneLine(text, 400) is { Length: > 0 } comment) detail.Append("   ").AppendLine(comment);
        }
    }

    private static ToolStepDisplayHeader Header(JsonElement step)
    {
        try { return step.Deserialize<AssistantToolStep>(Json) is { } receipt ? AssistantToolStepHeaders.Create(receipt) : new(); }
        catch (JsonException) { return new(); }
    }

    private static int? Offset(JsonElement step, int length) =>
        step.TryGetProperty("contentOffset", out var position) && position.ValueKind == JsonValueKind.Number
            && position.TryGetInt32(out var value) && value >= 0 ? Math.Min(value, length) : null;

    private static string Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() ?? "" : "";

    private static string OneLine(string value, int maximum)
    {
        var line = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= maximum ? line : line[..(maximum - 1)] + "…";
    }
}
