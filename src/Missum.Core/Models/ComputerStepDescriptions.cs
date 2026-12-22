using System.Text;
using System.Text.Json;

namespace Missum.Core.Models;

/// <summary>
/// Short descriptions of Computer-Use steps (computer.observe / computer.act): the header of a single tool row (the
/// agent tab) and the lines of the folded Computer-Use receipt in the chat. They come from the step's input, so a
/// running step already says what it does; its result adds the page or window once it is there.
/// </summary>
public static class ComputerStepDescriptions
{
    public static bool IsComputerTool(string tool) => tool is "computer.observe" or "computer.act";

    /// <param name="withPage">Also name the page an action acted on (the folded receipt has no other context).</param>
    public static string Describe(string tool, JsonElement input, JsonElement output, bool withPage = true)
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
                return "Seite durchsucht · „" + OneLine(query, 60) + "“" + SearchOutcome(Property(output, "search")) + picture
                    + (withPage ? pageSuffix : "");
            if (web) return "Seite gelesen" + picture + pageSuffix;
            var window = Text(output, "foregroundTitle");
            return "Bildschirm beobachtet" + picture
                + (window.Length > 0 ? " · " + OneLine(window, 80) : "");
        }
        string described;
        if (Property(input, "actions") is { ValueKind: JsonValueKind.Array } actions)
            described = Batch(actions);
        else
        {
            var kind = Text(input, "kind");
            described = Action(input);
            // Going back or forward is about the page it lands on.
            if (kind is "back" or "forward") return described + pageSuffix;
            if (kind == "navigate") return described;
        }
        return described + (withPage ? pageSuffix : "");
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
