using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Core.Models;

/// <summary>
/// Short descriptions of Computer-Use steps (computer.observe / computer.act): what stands beside "Computer-Use" in the
/// chat row of a step. They come from the step's input, so a running step already says what it does; its result adds the
/// names of the elements, the page or window, and why something failed.
/// </summary>
public static class ComputerStepDescriptions
{
    private const int MaximumNameCharacters = 60;
    private const int MaximumFailureCharacters = 160;

    public static string Describe(string tool, JsonElement input, JsonElement output)
    {
        output = Result(output);
        var failure = OneLine(Failure(output), MaximumFailureCharacters);
        if (Text(output, "errorCode") == ComputerUseTools.InUseErrorCode) return InUse(Failure(output));
        if (tool == "computer.observe") return failure.Length > 0 ? "Ansehen · " + failure : Observation(input, output);
        var actions = Actions(input);
        if (actions.Length > 1) return Chain(actions, output, failure);
        return DescribeAction(actions[0], ElementOf(output, 0)) + Page(actions[0], output) + (failure.Length > 0 ? " · " + failure : "");
    }

    /// <summary>The steps a computer.act call asks for: its chain, or the call itself as the only one.</summary>
    public static JsonElement[] Actions(JsonElement input) =>
        Property(input, "actions") is { ValueKind: JsonValueKind.Array } actions && actions.GetArrayLength() > 0
            ? [.. actions.EnumerateArray()] : [input];

    /// <summary>The result itself; receipts carry either it or the tool envelope around it.</summary>
    public static JsonElement Result(JsonElement output) => Property(output, "surface").ValueKind == JsonValueKind.Undefined
        && Property(output, "result") is { ValueKind: JsonValueKind.Object } result ? result : output;

    /// <summary>Why a call did not do everything it was asked for, in the words the model was told; empty when it did.</summary>
    public static string Failure(JsonElement output)
    {
        if (Text(output, "failed") is { Length: > 0 } named) return named;
        if (Text(output, "error") is { Length: > 0 } error) return error;
        return Text(output, "errorCode").Length > 0 || Text(output, "toolStatus") is "failed" or "denied"
            || Property(output, "failed").ValueKind == JsonValueKind.True ? Text(output, "message") : "";
    }

    /// <summary>The name of the element a step acted on, once the result tells it.</summary>
    public static string ElementOf(JsonElement output, int step) =>
        Property(output, "steps") is { ValueKind: JsonValueKind.Array } steps
            ? step < steps.GetArrayLength() ? Text(steps[step], "element") : "" : Text(output, "element");

    /// <summary>A window title without the word the capture puts in front of it.</summary>
    public static string WindowTitle(string title) => title.StartsWith("Fenster · ", StringComparison.Ordinal) ? title[10..] : title;

    /// <summary>One action in a few words: "Klick · Speichern", "Text eingeben · Name · „Ada“".</summary>
    /// <param name="element">The name of the element it went to; without one its number or position stands there.</param>
    public static string DescribeAction(JsonElement action, string element = "")
    {
        var kind = Text(action, "kind");
        var where = Where(action, element) is { Length: > 0 } place ? " · " + place : "";
        var text = Text(action, "text");
        var quoted = text.Length > 0 ? " · „" + OneLine(text, 60) + "“" : "";
        var target = Text(action, "target") is { Length: > 0 } program ? " · " + OneLine(program, 80) : "";
        return kind switch
        {
            "navigate" => "Seite öffnen · " + OneLine(Text(action, "url"), 100),
            "back" => "Zurück",
            "forward" => "Vorwärts",
            "click" or "double_click" or "right_click" or "middle_click" => Verb(kind) + where,
            "type" => "Text eingeben" + where + quoted + (Property(action, "submit").ValueKind == JsonValueKind.True ? " · absenden" : ""),
            "set_value" => "Wert setzen" + where + quoted,
            "select" => "Auswahl" + where + quoted,
            "keypress" => "Taste" + (Text(action, "key") is { Length: > 0 } key ? " · " + OneLine(key, 40) : ""),
            "scroll" => text.Length > 0 ? "Scrollen zu „" + OneLine(text, 60) + "“"
                : "Scrollen" + where + (decimal.TryParse(Text(action, "scrollY"), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var delta) && delta != 0 ? delta > 0 ? " · nach unten" : " · nach oben" : ""),
            "drag" => "Ziehen" + where + (Text(action, "endX") is { Length: > 0 } endX && Text(action, "endY") is { Length: > 0 } endY ? $" → {endX}, {endY}" : ""),
            "move" => "Maus bewegen" + where,
            "inspect" => "Untersuchen" + where,
            "focus" => "Fenster wechseln" + target,
            "window" => (Text(action, "windowAction") switch
            {
                "minimize" => "Fenster minimieren", "maximize" => "Fenster maximieren", "restore" => "Fenster wiederherstellen",
                "resize" => "Fenstergröße ändern" + (Text(action, "width") is { Length: > 0 } width ? " · " + width + " × " + Text(action, "height") : ""),
                "close" => "Fenster schließen", "focus" => "Fenster wechseln", _ => "Fenster",
            }) + target,
            "launch" => "Programm starten" + target,
            "wait" => "Warten" + (Text(action, "seconds") is { Length: > 0 } seconds ? " · " + seconds + " s" : ""),
            "" => "Aktion" + where,
            _ => OneLine(kind, 40) + where,
        };
    }

    private static string Where(JsonElement action, string element) => element.Length > 0 ? OneLine(element, MaximumNameCharacters)
        : Text(action, "elementIndex") is { Length: > 0 } index ? "Element " + index
        : Text(action, "x") is { Length: > 0 } x && Text(action, "y") is { Length: > 0 } y ? $"{x}, {y}" : "";

    private static string Observation(JsonElement input, JsonElement output)
    {
        var web = Text(output, "surface") == "web";
        var picture = web && Property(input, "image").ValueKind == JsonValueKind.True ? " · mit Bild" : "";
        if (Text(input, "query") is { Length: > 0 } query)
            return "Seite durchsuchen · „" + OneLine(query, 60) + "“" + SearchOutcome(Property(output, "search")) + picture;
        if (web) return "Seite lesen" + picture + (PageTitle(output) is { Length: > 0 } page ? " · " + page : "");
        if (Text(input, "scope") == "desktop") return "Bildschirm ansehen";
        return Text(output, "foregroundTitle") is { Length: > 0 } window ? "Fenster ansehen · " + OneLine(WindowTitle(window), 80) : "Ansehen";
    }

    /// <summary>Where an action led that says nothing about it itself: the page after going back, the window brought to the front.</summary>
    private static string Page(JsonElement action, JsonElement output)
    {
        var kind = Text(action, "kind");
        var place = kind is "back" or "forward" ? PageTitle(output)
            : kind == "focus" || kind == "window" && Text(action, "windowAction") is "focus" or "maximize" or "restore" or "resize"
                ? OneLine(WindowTitle(Text(Property(output, "after"), "foregroundTitle")), 80) : "";
        return place.Length > 0 ? " · " + place : "";
    }

    /// <summary>What a page search found (nothing while it runs).</summary>
    private static string SearchOutcome(JsonElement search)
    {
        var first = Property(search, "hits") is { ValueKind: JsonValueKind.Array } hits && hits.GetArrayLength() > 0 ? hits[0] : default;
        return Text(search, "found") switch
        {
            "exact" => " · gefunden" + (Text(first, "i") is { Length: > 0 } element ? " (Element " + element + ")" : ""),
            "hidden" => " · verborgen" + (Text(Property(first, "revealBy"), "i") is { Length: > 0 } opener ? " (öffnen mit Element " + opener + ")" : ""),
            "words" => " · nur die Wörter" + (Text(search, "section") is { Length: > 0 } section ? " in „" + OneLine(section, 60) + "“" : ""),
            "none" => " · nicht auf der Seite",
            _ => "",
        };
    }

    private static string PageTitle(JsonElement output)
    {
        var title = Text(Property(output, "page"), "title");
        if (title.Length == 0) title = Text(Property(output, "changes"), "title");
        return OneLine(title, 80);
    }

    /// <summary>"Computer-Use wird gerade von Subagent „Seite prüfen“ verwendet. …" beside the name of the tool.</summary>
    private static string InUse(string message)
    {
        const string Tool = "Computer-Use ", End = " verwendet.";
        var end = message.IndexOf(End, StringComparison.Ordinal);
        if (end >= 0) message = message[..(end + End.Length - 1)];
        return OneLine(message.StartsWith(Tool, StringComparison.Ordinal) ? message[Tool.Length..] : message, MaximumFailureCharacters);
    }

    /// <summary>A chain of steps; the same action in a row is named once, and a failure names the step it happened in.</summary>
    private static string Chain(JsonElement[] actions, JsonElement output, string failure)
    {
        var title = actions.Length + " Aktionen";
        if (failure.Length > 0)
        {
            var results = Property(output, "steps") is { ValueKind: JsonValueKind.Array } steps ? steps.EnumerateArray().ToArray() : [];
            var stopped = Array.FindIndex(results, static step => Text(step, "status") == "failed");
            if (stopped < 0) stopped = results.Length;
            return title + (results.Length > 0 && stopped < actions.Length
                ? $" · Schritt {stopped + 1}: {DescribeAction(actions[stopped], ElementOf(output, stopped))}" : "") + " · " + failure;
        }
        // "Klick · Sieben, Mal; Wert setzen · Name „Ada“, Menge „7“": what was done is named once for everything it was done to.
        const string Numbered = "Element ";
        var parts = new List<(string Verb, List<string> Objects)>();
        for (var index = 0; index < actions.Length; index++)
        {
            var words = DescribeAction(actions[index], ElementOf(output, index)).Split(" · ", 2);
            if (parts.Count == 0 || parts[^1].Verb != words[0]) parts.Add((words[0], []));
            if (words.Length > 1) parts[^1].Objects.Add(words[1].Replace(" · „", " „", StringComparison.Ordinal));
        }
        // Scrolled twice at the same place: once in the row, with the number of times.
        static IEnumerable<string> Counted(List<string> objects) => objects.CountBy(static name => name).Select(static pair => pair.Key + (pair.Value > 1 ? $" ({pair.Value}-mal)" : ""));
        return title + ": " + string.Join("; ", parts.Select(static part => part.Verb + (part.Objects.Count == 0 ? "" : " · "
            // "Element 25, 31, 32" instead of repeating the word.
            + (part.Objects.All(static name => name.StartsWith(Numbered, StringComparison.Ordinal) && name.AsSpan(Numbered.Length).IndexOfAnyExceptInRange('0', '9') < 0)
                ? Numbered + string.Join(", ", Counted([.. part.Objects.Select(static name => name[Numbered.Length..])])) : string.Join(", ", Counted(part.Objects))))));
    }

    private static string Verb(string kind) => kind switch
    {
        "double_click" => "Doppelklick", "right_click" => "Rechtsklick", "middle_click" => "Mittelklick", _ => "Klick",
    };

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string Text(JsonElement value, string name) => Property(value, name) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString() ?? "",
        { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
        _ => "",
    };

    private static string OneLine(string value, int maximum)
    {
        var line = new StringBuilder(Math.Min(value.Length, maximum + 1));
        foreach (var part in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0) line.Append(' ');
            line.Append(part);
            if (line.Length > maximum) break;
        }
        return line.Length <= maximum ? line.ToString() : line.ToString(0, maximum - 1) + "…";
    }
}
