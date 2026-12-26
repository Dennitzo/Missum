using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Core.Models;

/// <summary>
/// Short descriptions of Computer-Use steps (computer.observe / computer.act): the lines of the Computer-Use receipt in
/// the chat. They come from the step's input, so a running step already says what it does; its result adds the page or
/// window once it is there.
/// </summary>
public static class ComputerStepDescriptions
{
    /// <summary>
    /// How many actions a call carried out (while it runs: how many it was given). A look at the screen counts as one; a
    /// call that found the computer in use carried out none.
    /// </summary>
    public static int CountActions(string status, JsonElement input, JsonElement output)
    {
        if (Text(output, "errorCode") == ComputerUseTools.InUseErrorCode) return 0;
        if (Property(output, "steps") is { ValueKind: JsonValueKind.Array } done) return done.GetArrayLength();
        // Without the list of its steps a failed chain got no further than its first one.
        return status is not ("failed" or "denied") && Property(input, "actions") is { ValueKind: JsonValueKind.Array } actions
            ? actions.GetArrayLength() : 1;
    }

    /// <summary>Why a step failed, in the words the model was told; empty for a step that worked.</summary>
    public static string Failure(string status, JsonElement output) => status is not ("failed" or "denied") ? ""
        : Text(output, "error") is { Length: > 0 } error ? error : Text(output, "message");

    public static string Describe(string tool, JsonElement input, JsonElement output)
    {
        // Receipts carry either the result itself or the tool envelope around it.
        if (Property(output, "surface").ValueKind == JsonValueKind.Undefined
            && Property(output, "result") is { ValueKind: JsonValueKind.Object } result) output = result;
        var web = Text(output, "surface") == "web" || WebOnly(Text(input, "kind"));
        var page = web ? PageTitle(output) : "";
        var pageSuffix = page.Length > 0 ? " · " + page : "";
        if (tool == "computer.observe")
        {
            var picture = Property(input, "image").ValueKind == JsonValueKind.True ? " · mit Bild" : "";
            if (Text(input, "query") is { Length: > 0 } query)
                return "Seite durchsucht · „" + OneLine(query, 60) + "“" + SearchOutcome(Property(output, "search")) + picture;
            if (web) return "Seite gelesen" + picture + pageSuffix;
            var window = Text(output, "foregroundTitle");
            return "Bildschirm beobachtet" + picture
                + (window.Length > 0 ? " · " + OneLine(window, 80) : "");
        }
        if (Property(input, "actions") is { ValueKind: JsonValueKind.Array } actions) return Batch(actions);
        // Going back or forward is about the page it lands on.
        return Action(input) + (Text(input, "kind") is "back" or "forward" ? pageSuffix : "");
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

    private static bool WebOnly(string kind) => kind is "navigate" or "back" or "forward" or "select";

    private static string PageTitle(JsonElement output)
    {
        var title = Text(Property(output, "page"), "title");
        if (title.Length == 0) title = Text(Property(output, "changes"), "title");
        return OneLine(title, 80);
    }

    /// <summary>A chain of steps; clicks in a row read as one click on several elements.</summary>
    private static string Batch(JsonElement actions)
    {
        var parts = new List<string>();
        var count = 0;
        string? clickKind = null;
        var elements = new List<string>();
        void Flush()
        {
            if (clickKind is not null) parts.Add(Verb(clickKind) + " · Element " + string.Join(", ", elements));
            clickKind = null;
            elements.Clear();
        }
        foreach (var item in actions.EnumerateArray())
        {
            count++;
            var kind = Text(item, "kind");
            if (kind is "click" or "double_click" or "right_click" or "middle_click" && Text(item, "elementIndex") is { Length: > 0 } element)
            {
                if (clickKind != kind) Flush();
                clickKind = kind;
                elements.Add(element);
                continue;
            }
            Flush();
            parts.Add(Action(item));
        }
        Flush();
        return (count == 1 ? "1 Aktion" : count + " Aktionen") + (parts.Count > 0 ? ": " + string.Join("; ", parts) : "");
    }

    private static string Action(JsonElement action)
    {
        var kind = Text(action, "kind");
        var where = Text(action, "elementIndex") is { Length: > 0 } element ? " · Element " + element
            : Text(action, "x") is { Length: > 0 } x && Text(action, "y") is { Length: > 0 } y ? $" · {x}, {y}" : "";
        var text = Text(action, "text");
        var quoted = text.Length > 0 ? " · „" + OneLine(text, 60) + "“" : "";
        var target = Text(action, "target") is { Length: > 0 } program ? " · " + OneLine(program, 80) : "";
        return kind switch
        {
            "navigate" => "Geöffnet · " + OneLine(Text(action, "url"), 100),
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
            "drag" => "Ziehen" + where,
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
