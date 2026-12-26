using System.Text.Json;
using Missum.App.Pages;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ComputerStepBundlingTests
{
    private static JsonElement Step(string id, string tool, int offset, string status = "completed", object? input = null) =>
        JsonSerializer.SerializeToElement(new
        {
            id, tool, status, contentOffset = offset,
            inputJson = input is null ? "" : JsonSerializer.Serialize(input),
        });

    [Fact]
    public void ConsecutiveComputerStepsAndTheirCommentsBecomeOneReceipt()
    {
        const string content = "Intro. Starte Rechner. Tippe 12*7. Ergebnis 84.";
        JsonElement[] steps =
        [
            Step("o1", "computer.observe", 7),
            Step("a1", "computer.act", 23, input: new { kind = "launch", target = "calc" }),
            Step("a2", "computer.act", 35, input: new { kind = "type", text = "12*7=" }),
            Step("s1", "web.search", 47),
        ];

        var bundled = ComputerStepBundling.Bundle(steps, content).ToArray();

        Assert.Equal(2, bundled.Length);
        var group = bundled[0];
        Assert.Equal(ComputerStepBundling.GroupTool, group.GetProperty("tool").GetString());
        Assert.Equal("computer-group:o1", group.GetProperty("id").GetString());
        Assert.Equal("Computer-Use · 3 Aktionen", group.GetProperty("label").GetString());
        Assert.Equal("", group.GetProperty("summary").GetString());
        Assert.Equal("completed", group.GetProperty("status").GetString());
        Assert.Equal(7, group.GetProperty("contentOffset").GetInt32());
        Assert.Equal(35, ComputerStepBundling.ContentEnd(group));
        var detail = group.GetProperty("detail").GetString()!;
        Assert.Contains("1. **Bildschirm beobachtet**", detail);
        Assert.Contains("2. **Programm starten · calc**", detail);
        Assert.Contains("3. **Text eingeben · „12*7=“**", detail);
        Assert.Contains("Starte Rechner.", detail);
        Assert.Contains("Tippe 12*7.", detail);
        // The final answer after the last computer step stays in the visible chat text.
        Assert.DoesNotContain("Ergebnis 84.", detail);
        Assert.Equal("web.search", bundled[1].GetProperty("tool").GetString());
    }

    [Fact]
    public void ARunningStepKeepsTheReceiptRunningAndOtherToolsSplitRuns()
    {
        JsonElement[] steps =
        [
            Step("o1", "computer.observe", 0),
            Step("r1", "coding.read", 0),
            Step("o2", "computer.observe", 0),
            Step("a2", "computer.act", 0, "running", new { kind = "click", elementIndex = 4 }),
        ];

        var bundled = ComputerStepBundling.Bundle(steps, "").ToArray();

        Assert.Equal(["computer.session", "coding.read", "computer.session"], bundled.Select(step => step.GetProperty("tool").GetString()));
        Assert.Equal("Computer-Use · 1 Aktion", bundled[0].GetProperty("label").GetString());
        Assert.Equal("running", bundled[2].GetProperty("status").GetString());
        Assert.Contains("Klick · Element 4", bundled[2].GetProperty("detail").GetString());
    }

    /// <summary>The chat gets steps without their input and output; everything the receipt shows comes from their headers.</summary>
    [Fact]
    public void TheReceiptCountsActionsAndNamesFailuresFromHeadersAlone()
    {
        const string inUse = "Computer-Use wird gerade von Subagent „Seite prüfen“ verwendet. Maus, Tastatur und Browser kann nur ein Agent zur selben Zeit "
            + "bedienen; dieser Aufruf wurde nicht ausgeführt. Arbeite ohne Computer-Use weiter.";
        var look = Deferred("a", "computer.observe", "completed", "{}", """{"surface":"desktop","foregroundTitle":"Rechner"}""");
        var chain = Deferred("b", "computer.act", "completed",
            """{"actions":[{"kind":"click","elementIndex":1},{"kind":"click","elementIndex":2},{"kind":"type","text":"7"}]}""", """{"surface":"desktop","steps":[{},{},{}]}""");
        var stopped = Deferred("c", "computer.act", "failed",
            """{"actions":[{"kind":"click","elementIndex":3},{"kind":"click","elementIndex":4}]}""", """{"error":"Element 4 fehlt.","steps":[{}]}""");
        var refused = Deferred("d", "computer.observe", "failed", "{}",
            JsonSerializer.Serialize(new { error = inUse, errorCode = "computer.in_use" }));

        var group = Assert.Single(ComputerStepBundling.Bundle([look, chain, stopped], ""));
        Assert.Equal(("Computer-Use · 5 Aktionen", "failed", "Element 4 fehlt."), (group.GetProperty("label").GetString(),
            group.GetProperty("status").GetString(), group.GetProperty("summary").GetString()));
        Assert.Contains("1. **Bildschirm beobachtet · Rechner**", group.GetProperty("detail").GetString());
        Assert.Contains("2. **3 Aktionen: Klick · Element 1, 2; Text eingeben · „7“**", group.GetProperty("detail").GetString());
        Assert.Contains(" · fehlgeschlagen: Element 4 fehlt.", group.GetProperty("detail").GetString());

        // A call that found the computer in use did nothing: no count, the reason in the row and in full behind it.
        group = Assert.Single(ComputerStepBundling.Bundle([refused], ""));
        Assert.Equal("Computer-Use", group.GetProperty("label").GetString());
        Assert.StartsWith("Computer-Use wird gerade von Subagent „Seite prüfen“ verwendet.", group.GetProperty("summary").GetString());
        Assert.EndsWith(inUse, group.GetProperty("detail").GetString());
        Assert.Equal("Computer-Use · 1 Aktion", Assert.Single(ComputerStepBundling.Bundle([refused, look], "")).GetProperty("label").GetString());

        static JsonElement Deferred(string id, string tool, string status, string input, string output)
        {
            var step = new AssistantToolStep(id, tool, status, InputJson: input, OutputJson: output);
            return JsonSerializer.SerializeToElement(step with { DisplayHeader = AssistantToolStepHeaders.Create(step), InputJson = null, OutputJson = null,
                DetailsDeferred = true }, JsonSerializerOptions.Web);
        }
    }

    /// <summary>Thoughts between two computer steps are part of the receipt; what follows the last one stays visible.</summary>
    [Fact]
    public void OnlyWhatStandsBetweenComputerStepsIsFoldedIntoTheReceipt()
    {
        var message = JsonSerializer.SerializeToElement(new { role = "assistant", status = "streaming" });
        JsonElement[] steps =
        [
            Step("o1", "computer.observe", 0),
            Thought("t1", "Zuerst das Menü."),
            Step("a1", "computer.act", 0, input: new { kind = "click", elementIndex = 4 }),
            Thought("t2", "Das hat geklappt."),
        ];

        var blocks = NativeAssistantPage.BuildLogicalBlocks(message, "", steps, [], false, [], showReasoning: true);

        var receipt = Assert.Single(blocks, block => ComputerStepBundling.IsGroup(block.Data.ValueKind == JsonValueKind.Object
            && block.Data.TryGetProperty("id", out var id) ? id.GetString()! : ""));
        Assert.Contains("Zuerst das Menü.", receipt.Data.GetProperty("detail").GetString());
        Assert.DoesNotContain("Das hat geklappt.", receipt.Data.GetProperty("detail").GetString());
        Assert.Contains(blocks, block => block.Text.Contains("Das hat geklappt.", StringComparison.Ordinal));

        static JsonElement Thought(string id, string text) => JsonSerializer.SerializeToElement(new
            { id, tool = "assistant.reasoning", status = "completed", contentOffset = 0, detail = text });
    }
}
