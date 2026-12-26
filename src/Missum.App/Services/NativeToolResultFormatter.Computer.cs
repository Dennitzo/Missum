using System.Text.Json;
using Missum.Core.Models;

namespace Missum.App.Services;

internal static partial class NativeToolResultFormatter
{
    /// <summary>A Computer-Use call for its reader: every action with what came of it, then the window or page as it stood afterwards.</summary>
    private static IEnumerable<Block> ComputerReceipt(string tool, JsonElement input, JsonElement output, string status)
    {
        output = ComputerStepDescriptions.Result(output);
        var open = status is "running" or "pending";
        var failure = ComputerStepDescriptions.Failure(output);
        if (failure.Length == 0 && status is "failed" or "denied") failure = First(Text(output, "message"), "Die Aktion wurde nicht ausgeführt.");
        if (tool == "computer.observe")
        {
            if (open) yield return new("Beobachtung", "Wird ausgeführt.", "text");
            else if (failure.Length > 0) yield return new("Fehler", failure, "text");
            foreach (var block in ComputerView(output)) yield return block;
            yield break;
        }

        var actions = ComputerStepDescriptions.Actions(input);
        var results = Array(output, "steps").ToArray();
        // A call that failed as a whole did none of its steps; otherwise a single action has its result in the call itself.
        if (results.Length == 0 && actions.Length == 1 && !open) results = [output];
        var lines = new List<string>();
        for (var index = 0; index < actions.Length; index++)
        {
            var element = ComputerStepDescriptions.ElementOf(output, index);
            var line = (actions.Length > 1 ? index + 1 + ". " : "") + ComputerStepDescriptions.DescribeAction(actions[index], element);
            if (element.Length > 0 && Text(actions[index], "elementIndex") is { Length: > 0 } number) line += " (Element " + number + ")";
            var message = index < results.Length ? ComputerDesktopBroker.ForReader(Text(results[index], "message")) : "";
            lines.Add(line + "\n" + (open ? "Wird ausgeführt." : index >= results.Length ? "Nicht ausgeführt."
                : failure.Length > 0 && index == results.Length - 1 ? "Fehlgeschlagen: " + First(message, failure) : First(message, "Ausgeführt.")));
        }
        yield return new(actions.Length > 1 ? "Aktionen · " + actions.Length : "Aktion", string.Join("\n\n", lines), "text");
        if (failure.Length > 0 && results.Length == 0) yield return new("Fehler", failure, "text");
        for (var index = 0; index < actions.Length; index++)
            if (Text(actions[index], "text") is var text && (text.Length > 60 || text.Contains('\n')))
                yield return new("Eingegebener Text" + (actions.Length > 1 ? " · Aktion " + (index + 1) : ""), text, "text");

        var after = Property(output, "after");
        var facts = new List<string>();
        void Fact(string label, string value) { if (value.Length > 0) facts.Add(label + ": " + value); }
        Fact("Vorderes Fenster", ComputerWindow(Text(after, "foregroundTitle"), Text(after, "foregroundProcess")));
        Fact("Neue Fenster", string.Join(", ", Array(after, "openedWindows").Select(static item => ComputerStepDescriptions.WindowTitle(Scalar(item)))));
        Fact("Geschlossene Fenster", string.Join(", ", Array(after, "closedWindows").Select(static item => ComputerStepDescriptions.WindowTitle(Scalar(item)))));
        Fact("Eingabe bei", ComputerFocus(Text(after, "focus")));
        if (facts.Count > 0) yield return new("Danach", string.Join("\n", facts), "text");
        // What an inspected element is, and the picture the action was to bring along.
        if (Property(output, "element") is { ValueKind: JsonValueKind.Object } inspected)
            foreach (var block in Format(inspected, "", hidePatch: false)) yield return block with { Title = First(block.Title, "Element") };
        foreach (var block in ComputerView(Text(output, "surface") == "web" ? output : Property(output, "observation"))) yield return block;
    }

    /// <summary>What the model saw: a page of the Missum browser or a window of the desktop.</summary>
    private static IEnumerable<Block> ComputerView(JsonElement seen)
    {
        if (Text(seen, "notice") is { Length: > 0 } notice) yield return new("Hinweis", notice, "text");
        if (Text(seen, "surface") != "web")
        {
            var window = new[] { ComputerWindow(Text(seen, "foregroundTitle"), Text(Property(seen, "app"), "process")), Text(seen, "url"),
                Text(seen, "width") is { Length: > 0 } width ? width + " × " + Text(seen, "height") + " Pixel" : "", Text(seen, "grid") };
            if (window.Where(static fact => fact.Length > 0).ToArray() is { Length: > 0 } facts) yield return new("Fenster", string.Join("\n", facts), "text");
            if (ComputerElements(seen, "elements") is { Length: > 0 } controls) yield return new("Bedienelemente · " + controls.Length, string.Join("\n", controls), "text");
            var windows = Array(seen, "windows").Select(static item => ComputerWindow(Text(item, "title"), Text(item, "process"))).ToArray();
            if (windows.Length > 0) yield return new("Offene Fenster · " + windows.Length, string.Join("\n", windows), "text");
            yield break;
        }
        if (Property(seen, "search") is { ValueKind: JsonValueKind.Object } search)
        {
            var hits = Array(search, "hits").Select(static hit => First(Text(hit, "text"), Text(hit, "tag"))
                + (Text(hit, "i") is { Length: > 0 } number ? " (Element " + number + ")" : "")).Where(static hit => hit.Length > 0);
            yield return new("Suche nach „" + Text(search, "query") + "“", string.Join("\n", new[] { Text(search, "found") switch
            {
                "exact" => "Gefunden", "hidden" => "Gefunden, aber verborgen", "words" => "Nur die einzelnen Wörter gefunden", "none" => "Nicht auf der Seite", var other => other,
            } }.Concat(hits).Append(Text(search, "note")).Where(static line => line.Length > 0)), "text");
        }
        if (Property(seen, "changes") is { ValueKind: JsonValueKind.String } none) yield return new("Änderungen auf der Seite", none.GetString()!, "text");
        else if (Property(seen, "changes") is { ValueKind: JsonValueKind.Object } changes)
        {
            var lines = new List<string>();
            if (Text(changes, "title") is { Length: > 0 } title) lines.Add("Titel: " + title);
            lines.AddRange(ComputerElements(changes, "added").Select(static line => "Neu: " + line));
            lines.AddRange(ComputerElements(changes, "changed").Select(static line => "Geändert: " + line));
            if (Array(changes, "removed").Count() is > 0 and var removed) lines.Add(removed == 1 ? "Ein Element ist verschwunden." : removed + " Elemente sind verschwunden.");
            if (Text(changes, "text") is { Length: > 0 } added) lines.Add("Neuer Text: " + added);
            if (Text(changes, "textRemoved") is { Length: > 0 } gone) lines.Add("Entfallener Text: " + gone);
            if (lines.Count > 0) yield return new("Änderungen auf der Seite", string.Join("\n", lines), "text");
        }
        var page = Property(seen, "page");
        if (new[] { Text(page, "title"), Text(page, "url") }.Where(static fact => fact.Length > 0).ToArray() is { Length: > 0 } names)
            yield return new("Seite", string.Join("\n", names), "text");
        if (ComputerElements(page, "elements") is { Length: > 0 } elements) yield return new("Bedienelemente · " + elements.Length, string.Join("\n", elements), "text");
        if (Text(page, "text") is { Length: > 0 } text) yield return new("Text der Seite", text, "plain");
    }

    private static string ComputerWindow(string title, string process) =>
        ComputerStepDescriptions.WindowTitle(title) + (process.Length > 0 ? " (" + process + ")" : "");

    /// <summary>"5. Eingabefeld · Name: Ada Lovelace": one line per control, with what it holds.</summary>
    private static string[] ComputerElements(JsonElement owner, string key) => [.. Array(owner, key).Where(static item => item.ValueKind == JsonValueKind.Object).Select(static item =>
        Text(item, "i") + ". " + ComputerElementKind(item) + (First(Text(item, "name"), Text(item, "text"), Text(item, "placeholder")) is { Length: > 0 } name ? " · " + name : "")
            + (Text(item, "value") is { Length: > 0 } value ? ": " + value.ReplaceLineEndings(" ⏎ ") : "")
            + Property(item, "checked").ValueKind switch { JsonValueKind.True => ": an", JsonValueKind.False => ": aus", _ => "" }
            + (Text(item, "min") is { Length: > 0 } minimum ? $" ({minimum} bis {Text(item, "max")})" : "")
            + (Property(item, "enabled").ValueKind == JsonValueKind.False ? " (gesperrt)" : ""))];

    /// <summary>The control with the keyboard focus, which a result names as "Edit \"Name\"".</summary>
    private static string ComputerFocus(string focus) => focus.Split(' ', 2) is [var type, ['"', .. var name, '"']]
        ? ComputerElementKind(type) + (name.Length > 0 ? " · " + name : "") : focus.Contains(' ') ? focus : ComputerElementKind(focus);

    /// <summary>Program windows name the type of a control, web pages its role or tag.</summary>
    private static string ComputerElementKind(JsonElement item)
    {
        var tag = Text(item, "tag");
        return First(ComputerElementKind(tag.Length == 0 ? Text(item, "type") : First(Text(item, "role"), tag == "input" ? "input:" + Text(item, "type") : tag)), "Element");
    }

    private static string ComputerElementKind(string kind) => kind switch
    {
        "Button" or "SplitButton" or "button" or "input:submit" or "input:button" => "Schaltfläche",
        "Edit" or "textarea" or "textbox" or "searchbox" => "Eingabefeld",
        "ComboBox" or "combobox" or "select" => "Auswahlfeld",
        "CheckBox" or "checkbox" or "switch" or "input:checkbox" => "Kontrollkästchen",
        "RadioButton" or "radio" or "input:radio" => "Option",
        "Slider" or "slider" or "input:range" => "Regler",
        "Spinner" => "Drehfeld", "List" or "listbox" => "Liste", "Tab" => "Reiter", "TabItem" or "tab" => "Reiter",
        "ListItem" or "DataItem" or "TreeItem" or "option" => "Eintrag", "Menu" or "MenuBar" => "Menü", "MenuItem" or "menuitem" => "Menüpunkt",
        "Hyperlink" or "a" or "link" => "Link", "Image" or "img" => "Bild", "Document" => "Dokument", "Table" or "DataGrid" => "Tabelle",
        "Tree" => "Baum", "Header" => "Kopfzeile", "HeaderItem" => "Spaltenkopf", "ToolBar" => "Werkzeugleiste", "StatusBar" => "Statusleiste",
        "TitleBar" => "Titelleiste", "Pane" or "Group" => "Bereich", "Thumb" => "Ziehgriff", "Window" => "Fenster", "Calendar" => "Kalender", "Custom" => "Element",
        _ => kind.StartsWith("input:", StringComparison.Ordinal) ? "Eingabefeld" : kind,
    };
}
