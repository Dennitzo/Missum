using System.Text.Json;
using Missum.App.Pages;

namespace Missum.Tests;

public sealed class NativePlanModeTests
{
    private const string Marker = "```assistant-plan\n{\"kind\":\"plan\",\"title\":\"Pi-Berechnung\"}\n```";

    [Theory]
    [InlineData("", "\n\n## Umsetzung\nPython-Skript schreiben.", "# Pi-Berechnung\n\n## Umsetzung\nPython-Skript schreiben.")]
    [InlineData("## Umsetzung\nPython-Skript schreiben.\n\n", "", "# Pi-Berechnung\n\n## Umsetzung\nPython-Skript schreiben.")]
    [InlineData("## Umsetzung\n\n", "\n\n## Prüfung", "# Pi-Berechnung\n\n## Umsetzung\n\n## Prüfung")]
    [InlineData("", "", "")]
    public void HidesOnlyTheMarkerAndApprovesTheVisiblePlan(string before, string after, string expectedPlan)
    {
        var content = before + Marker + after;
        var visible = NativeAssistantPage.HidePlanPayload(content);

        Assert.Equal(before + new string(' ', Marker.Length) + after, visible);
        Assert.Equal(expectedPlan, NativeAssistantPage.PlanApprovalText(content));
    }

    [Fact]
    public void KeepsTitleOnlyOnceWhenThePlanAlreadyStartsWithIt()
    {
        const string content = "# Pi-Berechnung\n\n## Umsetzung\nBerechnen.\n\n" + Marker;
        Assert.Equal("# Pi-Berechnung\n\n## Umsetzung\nBerechnen.", NativeAssistantPage.PlanApprovalText(content));
    }

    [Fact]
    public void KeepsMarkdownTitleOnlyOnceAndIncludesAllContent()
    {
        const string content = "```assistant-plan\n{\"kind\":\"plan\",\"title\":\"Mein Plan\",\"markdown\":\"# Mein Plan\\n\\n## Ziel\\nPlantext\"}\n```";
        Assert.Equal("# Mein Plan\n\n## Ziel\nPlantext", NativeAssistantPage.PlanApprovalText(content));
    }

    [Fact]
    public void PreviewIsBoundedAndOmitsRepeatedHeading()
    {
        var preview = NativeAssistantPage.PlanPreview("# Mein Plan\n\n" + new string('a', 500), "Mein Plan");
        Assert.True(preview.Length <= 260);
        Assert.DoesNotContain("Mein Plan", preview);
        Assert.EndsWith("…", preview);
    }

    [Fact]
    public void ApprovesMarkdownWithCodeFenceInsideTheJsonField()
    {
        const string content = "```assistant-plan\n{\"kind\":\"plan\",\"markdown\":\"Prüfen mit:\\n```sh\\npython main.py\\n```\"}\n```";
        Assert.Equal("Prüfen mit:\n```sh\npython main.py\n```", NativeAssistantPage.PlanApprovalText(content));
    }

    [Theory]
    [InlineData("## Offene Fragen", true)]
    [InlineData("**Offene Fragen:**", false)]
    [InlineData("Offene Fragen", false)]
    public void OpenDecisionsBecomeQuestionsAndBlockApproval(string heading, bool insidePlan)
    {
        var questions = heading + "\n\n1. Welche Lesarten umfasst Brennleuchten.\n"
            + "   Sollen alle drei vorkommen.\n"
            + "2. Wo stehen die Musterlösungen.\n"
            + "3. Werden Fotografien bereitgestellt.";
        var markdown = insidePlan ? "## Umsetzung\nGliederung erstellen.\n\n" + questions
            : "## Umsetzung\nGliederung erstellen.";
        var payload = JsonSerializer.Serialize(new { kind = "plan", title = "Publikation", markdown });
        var content = "```assistant-plan\n" + payload + "\n```" + (insidePlan ? "" : "\n\n" + questions);

        Assert.Empty(NativeAssistantPage.PlanApprovalText(content));
        Assert.Equal([
            "Welche Lesarten umfasst Brennleuchten. Sollen alle drei vorkommen.",
            "Wo stehen die Musterlösungen.",
            "Werden Fotografien bereitgestellt."
        ], NativeAssistantPage.ReadOpenPlanQuestions(questions));
    }

    [Fact]
    public void NoOpenDecisionsKeepsPlanWithResearchQuestionsAndExamplesApprovable()
    {
        const string markdown = "## Offene Forschungsfragen\n- Welche Eigenschaften hat das Metall?\n\n"
            + "```text\n## Offene Fragen\n1. Beispiel im Codeblock?\n```\n\n"
            + "## Offene Fragen\nKeine.\n\n## Prüfung\nBefunde mit Quellen vergleichen.";
        var payload = JsonSerializer.Serialize(new { kind = "plan", title = "Publikation", markdown });

        Assert.Equal("# Publikation\n\n" + markdown,
            NativeAssistantPage.PlanApprovalText("```assistant-plan\n" + payload + "\n```"));
    }

    [Fact]
    public void ExplicitQuestionsOnPlanPayloadBlockApproval()
    {
        const string content = "```assistant-plan\n{\"kind\":\"plan\",\"markdown\":\"## Umsetzung\","
            + "\"questions\":[{\"text\":\"Welche Lesart ist gemeint?\"}]}\n```";

        Assert.Empty(NativeAssistantPage.PlanApprovalText(content));
    }

    [Fact]
    public void RecognizesEscapedMarkdownListNumbersAndHardLineBreaks()
    {
        const string markdown = "Offene Fragen\\\n\n1\\. Welche Lesart.\\\n\n2\\. Welcher Anhang.";

        Assert.Equal(["Welche Lesart.", "Welcher Anhang."], NativeAssistantPage.ReadOpenPlanQuestions(markdown));
    }

    [Fact]
    public void ReadsACompletePayloadWithoutClosingFenceButNoTruncatedOne()
    {
        const string open = "```assistant-plan\n{\"kind\":\"plan\",\"title\":\"Plan\",\"markdown\":\"Schritte\"}";
        Assert.Equal("# Plan\n\nSchritte", NativeAssistantPage.PlanApprovalText(open));
        Assert.Empty(NativeAssistantPage.PlanApprovalText(open[..^5]));
        Assert.Equal(open[..^5], NativeAssistantPage.PlanReadableText(open[..^5]));
    }

    [Fact]
    public void ReadableTextNeverContainsTheJsonOfTheBlock()
    {
        const string plan = "```assistant-plan\n{\"kind\":\"plan\",\"title\":\"Plan\",\"markdown\":\"Schritte\"}\n```";
        const string questions = "Kurz vorab.\n\n```assistant-plan\n{\"kind\":\"questions\",\"questions\":[{\"text\":\"Welche Kamera?\","
            + "\"options\":[{\"label\":\"Webcam\",\"description\":\"Extern\"},{\"label\":\"Keine\"}]}]}\n```";
        Assert.Equal("# Plan\n\nSchritte", NativeAssistantPage.PlanReadableText(plan));
        Assert.Equal("Kurz vorab.\n\nWelche Kamera?\n- Webcam: Extern\n- Keine", NativeAssistantPage.PlanReadableText(questions));
        Assert.Equal("Normale Antwort", NativeAssistantPage.PlanReadableText("Normale Antwort"));
    }

    [Theory]
    [InlineData("""{"label":"Webcam","description":"Extern","recommended":true}""", "Webcam", "Extern", true)]
    [InlineData("""{"label":"Webcam (Empfohlen)","description":"Extern"}""", "Webcam", "Extern", true)]
    [InlineData("""{"label":"Empfohlen: Webcam"}""", "Webcam", "", true)]
    [InlineData("""{"label":"Empfohlen","description":"Extern"}""", "Extern", "", true)]
    [InlineData("""{"label":"Nicht empfohlene Variante"}""", "Nicht empfohlene Variante", "", false)]
    [InlineData("\"Webcam\"", "Webcam", "", false)]
    [InlineData("5", "", "", false)]
    public void ReadsTheRecommendationWhereverTheModelWritesIt(string json, string label, string description, bool recommended) =>
        Assert.Equal(new NativeAssistantPage.PlanOption(label, description, recommended),
            NativeAssistantPage.ReadPlanOption(JsonSerializer.Deserialize<JsonElement>(json)));

    [Theory]
    [InlineData("## Offene Fragen\nKeine. Alles ist geklärt.")]
    [InlineData("## 5. Offene Fragen\n- Keine offenen Fragen mehr.")]
    [InlineData("## Offene Fragen\n\n---\n\n## Prüfung\n1. Test ausführen")]
    [InlineData("## Open questions\nNone.")]
    [InlineData("## Open questions\nNo questions.")]
    [InlineData("## Offene Fragen\nKeine Fragen.")]
    [InlineData("## Offene Fragen\nKeine weiteren offenen Fragen.")]
    [InlineData("## Offene Fragen\nKeine offenen Fragen oder Entscheidungen.")]
    [InlineData("## Offene Fragen\nAktuell gibt es keine offenen Fragen.")]
    [InlineData("## Offene Fragen\nAlle Fragen sind geklärt.")]
    public void SettledQuestionSectionsDoNotBlockApproval(string plan) => Assert.Empty(NativeAssistantPage.ReadOpenPlanQuestions(plan));

    [Theory]
    [InlineData("## 5. Offene Fragen\n1. Welcher Port?", "Welcher Port?")]
    [InlineData("## Offene Fragen\nKeine Datenbank vorhanden, soll eine angelegt werden?", "Keine Datenbank vorhanden, soll eine angelegt werden?")]
    [InlineData("## Offene Fragen\nKeine, außer der Wahl der Datenbank: SQLite oder Postgres.", "Keine, außer der Wahl der Datenbank: SQLite oder Postgres.")]
    [InlineData("## Offene Fragen\nKeine offenen Fragen, aber bitte entscheide zwischen A und B.", "Keine offenen Fragen, aber bitte entscheide zwischen A und B.")]
    public void RealQuestionsStillBlockApproval(string plan, string question) =>
        Assert.Equal([question], NativeAssistantPage.ReadOpenPlanQuestions(plan));

    [Theory]
    [InlineData("""{"kind":"questions","questions":[{"question":"Welcher Port?"}]}""", "Welcher Port?")]
    [InlineData("""{"kind":"questions","questions":["Welcher Port?"]}""", "Welcher Port?")]
    [InlineData("""{"kind":"questions","questions":[{"id":"q1"}]}""", null)]
    [InlineData("""{"kind":"plan","title":"Plan"}""", null)]
    public void ABlockWithoutUsableContentStaysReadableInsteadOfVanishing(string payload, string? readable)
    {
        var content = "```assistant-plan\n" + payload + "\n```";
        Assert.Equal(readable ?? content, NativeAssistantPage.PlanReadableText(content));
        Assert.Empty(NativeAssistantPage.PlanApprovalText(content));
    }

    [Fact]
    public void AnswersWithBlankLinesAreReadBackCompletely()
    {
        (string, string)[] answers = [("Erste Frage?", "Absatz eins\n\nAbsatz zwei"), ("Zweite Frage?", "Kurz")];
        var text = NativeAssistantPage.PlanAnswersText(answers);
        Assert.Equal(answers, NativeAssistantPage.ParsePlanAnswers(text, ["Erste Frage?", "Zweite Frage?"]));
    }
}
