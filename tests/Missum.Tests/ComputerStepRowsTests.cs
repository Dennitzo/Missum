using System.Text.Json;
using Missum.App.Pages;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>Computer-Use in the chat: every call is a row of its own, the model's texts stand between them, and the tab tells the rest.</summary>
public sealed class ComputerStepRowsTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private static JsonElement Step(string id, string tool, int offset, string input, string output = "{}", string status = "completed")
    {
        // The chat gets steps without their input and output; what a row shows comes from its header alone.
        var step = new AssistantToolStep(id, tool, status, InputJson: input, OutputJson: output) { ContentOffset = offset };
        return JsonSerializer.SerializeToElement(step with { DisplayHeader = AssistantToolStepHeaders.Create(step), InputJson = null, OutputJson = null,
            DetailsDeferred = true }, JsonSerializerOptions.Web);
    }

    private static string[] Rows(string status, string content, bool showReasoning, params JsonElement[] steps) =>
        [.. NativeAssistantPage.BuildLogicalBlocks(JsonSerializer.SerializeToElement(new { role = "assistant", status }), content, steps, [], false, [], showReasoning: showReasoning)
            .Where(static block => block.Kind != "header")
            .Select(static block => block.Kind == "text" ? block.Text.Trim() : block.Data.GetProperty("tool").GetString() == "assistant.activity" ? "Denke nach"
                : "[" + block.Data.GetProperty("id").GetString() + "]")];

    [Theory]
    [InlineData("completed")]
    [InlineData("streaming")]
    public void EveryCallIsARowWithTheTextsOfTheModelBetween(string status)
    {
        const string content = "Ich starte den Rechner. Jetzt tippe ich. Das Ergebnis ist 84.";
        Assert.Equal(["Ich starte den Rechner.", "[start]", "[sehen]", "Jetzt tippe ich.", "[tippen]", "Das Ergebnis ist 84."], Rows(status, content, false,
            Step("start", "computer.act", 23, """{"kind":"launch","target":"calc"}"""),
            Step("sehen", "computer.observe", 23, "{}", """{"surface":"desktop","foregroundTitle":"Fenster · Rechner"}"""),
            Step("tippen", "computer.act", 40, """{"kind":"type","text":"12*7="}""")));
    }

    [Fact]
    public void ThoughtsStandBetweenTheStepsLikeWithEveryOtherTool()
    {
        var thought = JsonSerializer.SerializeToElement(new { id = "t", tool = "assistant.reasoning", status = "completed", contentOffset = 0, detail = "Zuerst das Menü." });
        JsonElement[] steps = [Step("a", "computer.observe", 0, "{}"), thought, Step("b", "computer.act", 0, """{"kind":"click","elementIndex":4}""")];
        Assert.Equal(["[a]", "Zuerst das Menü.", "[b]", "Denke nach"], Rows("streaming", "", true, steps));
        Assert.Equal(["[a]", "[b]", "Denke nach"], Rows("streaming", "", false, steps));
    }

    private static string Tab(string tool, string input, string output, string status = "completed") => string.Join("\n---\n",
        NativeToolResultFormatter.Receipt(tool, Json(input), Json(output), status).Select(static block => "# " + block.Title + "\n" + block.Text));

    [Fact]
    public void TheTabTellsWhatCameOfEveryAction()
    {
        var shown = Tab("computer.act", """
            {"observationId":"o1","actions":[{"kind":"click","elementIndex":5},{"kind":"set_value","elementIndex":15,"text":"40"},{"kind":"keypress","key":"enter"}]}
            """, """
            {"surface":"desktop","status":"failed","message":"Der Regler „Stufe“ nimmt Werte von 0 bis 10.","errorCode":"computer.action_not_executed","toolStatus":"failed",
             "steps":[{"kind":"click","status":"completed","message":"„Express“ ist jetzt an.","element":"Express"},
                      {"kind":"set_value","status":"failed","message":"Der Regler „Stufe“ nimmt Werte von 0 bis 10.","element":"Stufe"}]}
            """, "failed");
        Assert.Contains("# Aktionen · 3\n1. Klick · Express (Element 5)\n„Express“ ist jetzt an.\n\n2. Wert setzen · Stufe · „40“ (Element 15)\n"
            + "Fehlgeschlagen: Der Regler „Stufe“ nimmt Werte von 0 bis 10.\n\n3. Taste · enter\nNicht ausgeführt.", shown);
    }

    [Fact]
    public void TheTabShowsTheWindowAfterAnAction()
    {
        var shown = Tab("computer.act", """{"kind":"click","elementIndex":4,"image":true}""", """
            {"surface":"desktop","status":"completed","message":"Aktion ausgeführt. Prüfe after; beobachte den Desktop erneut, wenn du den neuen Zustand sehen willst.","element":"Speichern",
             "after":{"foregroundTitle":"Fenster · Bestellung","foregroundProcess":"shop","openedWindows":["Fenster · Hinweis"],"closedWindows":[],"focus":"Button \"OK\""},
             "observation":{"surface":"desktop","foregroundTitle":"Fenster · Bestellung","app":{"process":"shop"},"width":800,"height":600,"windows":[{"title":"Fenster · Bestellung","process":"shop"}],
               "elements":[{"i":1,"type":"Edit","name":"Notiz","value":"Bitte klingeln\nHintereingang"},{"i":2,"type":"CheckBox","name":"Express","checked":true},{"i":3,"type":"Slider","name":"Stufe","value":"4","min":0,"max":10},{"i":4,"type":"Button","name":"Speichern","enabled":false}]}}
            """);
        // The advice to the model is left out.
        Assert.StartsWith("# Aktion\nKlick · Speichern (Element 4)\nAktion ausgeführt.\n---\n", shown);
        Assert.Contains("# Danach\nVorderes Fenster: Bestellung (shop)\nNeue Fenster: Hinweis\nEingabe bei: Schaltfläche · OK", shown);
        Assert.Contains("# Bedienelemente · 4\n1. Eingabefeld · Notiz: Bitte klingeln ⏎ Hintereingang\n2. Kontrollkästchen · Express: an\n3. Regler · Stufe: 4 (0 bis 10)\n4. Schaltfläche · Speichern (gesperrt)", shown);
        Assert.Contains("# Offene Fenster · 1\nBestellung (shop)", shown);
    }

    [Fact]
    public void TheTabShowsPagesTheirChangesAndSearches()
    {
        var changed = Tab("computer.act", """{"kind":"click","elementIndex":2}""", """
            {"surface":"web","observationId":"web-3","message":"Geklickt: Element 2","element":"Buchen","changes":{"title":"Bestätigung","added":[{"i":9,"tag":"a","text":"Drucken"}],"removed":[2],"text":"Buchung WN-13906"}}
            """);
        Assert.Contains("# Aktion\nKlick · Buchen (Element 2)\nGeklickt: Element 2", changed);
        Assert.Contains("# Änderungen auf der Seite\nTitel: Bestätigung\nNeu: 9. Link · Drucken\nEin Element ist verschwunden.\nNeuer Text: Buchung WN-13906", changed);

        var page = Tab("computer.observe", "{}", """
            {"surface":"web","observationId":"web-1","page":{"url":"http://localhost/preise","title":"Preise","elements":[{"i":1,"tag":"input","type":"checkbox","text":"Newsletter","checked":false}],"text":"Tarif Plus 214 €"}}
            """);
        Assert.Contains("# Seite\nPreise\nhttp://localhost/preise", page);
        Assert.Contains("1. Kontrollkästchen · Newsletter: aus", page);
        Assert.Contains("# Text der Seite\nTarif Plus 214 €", page);

        Assert.Contains("# Suche nach „Plus“\nGefunden\nTarif Plus (Element 7)", Tab("computer.observe", """{"query":"Plus"}""",
            """{"surface":"web","search":{"query":"Plus","found":"exact","hits":[{"i":7,"tag":"h2","text":"Tarif Plus"}]}}"""));
    }

    [Fact]
    public void LongInputStandsInFullAndARefusedOrRunningCallSaysSo()
    {
        var text = string.Join('\n', Enumerable.Range(1, 9).Select(static line => "Zeile " + line + " der Notiz"));
        Assert.Contains("# Eingegebener Text\n" + text, Tab("computer.act", JsonSerializer.Serialize(new { kind = "set_value", elementIndex = 3, text }), "{}"));
        Assert.Equal("# Fehler\nComputer-Use wird gerade verwendet.", Tab("computer.observe", "{}", """{"error":"Computer-Use wird gerade verwendet.","errorCode":"computer.in_use"}""", "failed"));
        Assert.Contains("Wird ausgeführt.", Tab("computer.act", """{"kind":"wait","seconds":2}""", "{}", "running"));
    }
}
