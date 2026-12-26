using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Extensions;

namespace Missum.Tests;

/// <summary>Computer-Use on web pages: one tool pair for the Missum browser and the desktop.</summary>
public sealed class ComputerBrowserTests
{
    [Fact]
    public void ComputerUseIsTheOnlyComputerToolAndOffersWebAndDesktop()
    {
        Assert.DoesNotContain(BuiltInExtensionCatalog.Actions, item => item.DisplayName.Contains("Browser", StringComparison.Ordinal));
        Assert.DoesNotContain(BuiltInExtensionIds.All, id => id.Contains("browser", StringComparison.Ordinal));
        var action = Assert.Single(BuiltInExtensionCatalog.Actions, item => item.ActionId == BuiltInActionIds.ComputerUse);
        Assert.Equal("Computer-Use", action.DisplayName);
        Assert.Contains("Missum-Browser", action.Description, StringComparison.Ordinal);
        var tools = BuiltInExtensionCatalog.Tools.Where(item => item.ActionId == BuiltInActionIds.ComputerUse).ToArray();
        Assert.Equal(["computer.observe", "computer.act"], tools.Select(tool => tool.ModelToolName));
        Assert.DoesNotContain(BuiltInExtensionCatalog.Tools, tool => tool.ModelToolName.StartsWith("browser.", StringComparison.Ordinal));
        var act = tools[1].InputSchema;
        // observationId is optional: navigate, back, forward, launch and wait need none.
        Assert.Empty(act.GetProperty("required").EnumerateArray());
        Assert.Equal(BuiltInExtensionCatalog.ComputerActionKinds,
            act.GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains("navigate", BuiltInExtensionCatalog.ComputerActionKinds);
        var batch = act.GetProperty("properties").GetProperty("actions");
        Assert.Equal(BuiltInExtensionCatalog.ComputerMaximumBatchActions, batch.GetProperty("maxItems").GetInt32());
        // The tool grammar takes listed fields of a nested object only in their order: a step lists nothing but its kind, so
        // that a model that writes the text or the amount first can still say where.
        var step = batch.GetProperty("items");
        Assert.Equal(["kind"], step.GetProperty("properties").EnumerateObject().Select(field => field.Name));
        Assert.True(step.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("kind", Assert.Single(step.GetProperty("required").EnumerateArray()).GetString());
        Assert.True(tools[0].InputSchema.GetProperty("properties").TryGetProperty("image", out _));
        Assert.True(tools[0].InputSchema.GetProperty("properties").TryGetProperty("query", out _));
    }

    [Fact]
    public void BrokerValidatesSingleStepsAndBatches()
    {
        LocalToolBroker.ValidateProposal(Proposal("computer.observe", """{"query":"Preis","maxTextCharacters":500}""", ToolRiskClass.ReadOnly));
        LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"kind":"navigate","url":"localhost:5173/x"}"""));
        LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"observationId":"web-3","image":true,"actions":[{"kind":"click","elementIndex":4},{"kind":"type","elementIndex":5,"text":"a","submit":true}]}"""));
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"kind":"click","actions":[{"kind":"click"}]}""")));
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"kind":"script"}""")));
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"actions":[{"elementIndex":1}]}""")));
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"kind":"type","submit":"ja"}""")));
        // A field nobody knows is named, with the ones there are.
        var unknown = Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"actions":[{"kind":"click","element":4}]}""")));
        Assert.Contains("„element“", unknown.Message, StringComparison.Ordinal);
        Assert.Contains("elementIndex", unknown.Message, StringComparison.Ordinal);
        // Slow programs and long texts (what the keyboard may type into a program window is checked there).
        LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"kind":"wait","seconds":120}"""));
        LocalToolBroker.ValidateProposal(Proposal("computer.act", "{\"kind\":\"type\",\"text\":\"" + new string('a', 100_000) + "\"}"));
        var many = "{\"actions\":[" + string.Join(',', Enumerable.Repeat("""{"kind":"wait"}""", BuiltInExtensionCatalog.ComputerMaximumBatchActions + 1)) + "]}";
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", many)));
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act", """{"kind":"navigate","url":"x"}""", ToolRiskClass.ReadOnly)));
    }

    [Fact]
    public void WebStepsNormalizeAddressesAndRejectInvalidOnes()
    {
        Assert.Equal("https://example.com/path", LocalToolBroker.WebAction(Json("""{"kind":"navigate","url":"example.com/path"}""")).Url);
        Assert.Equal("http://localhost:5173/lernen", LocalToolBroker.WebAction(Json("""{"kind":"navigate","url":"localhost:5173/lernen"}""")).Url);
        var launched = LocalToolBroker.WebAction(Json("""{"kind":"launch","target":"https://example.com"}"""));
        Assert.Equal(("navigate", "https://example.com/"), (launched.Kind, launched.Url));
        var typed = LocalToolBroker.WebAction(Json("""{"kind":"type","elementIndex":3,"text":"Relativität","submit":true}"""));
        Assert.Equal((3, "Relativität", true), (typed.ElementIndex, typed.Text, typed.Submit));
        Assert.Equal((10d, 20d), (LocalToolBroker.WebAction(Json("""{"kind":"click","x":10,"y":20,"coordinateSpace":"pixels"}""")).X!.Value,
            LocalToolBroker.WebAction(Json("""{"kind":"click","x":10,"y":20}""")).Y!.Value));
        foreach (var invalid in new[]
        {
            """{"kind":"navigate","url":"file:///C:/Windows/win.ini"}""", """{"kind":"navigate","url":"javascript:alert(1)"}""",
            """{"kind":"navigate"}""", """{"kind":"click"}""", """{"kind":"type","elementIndex":2}""", """{"kind":"select","elementIndex":2}""",
            """{"kind":"keypress","key":"zauber"}""", """{"kind":"click","x":10,"y":20,"coordinateSpace":"normalized1000"}""",
            """{"kind":"drag","elementIndex":2}""",
        })
            Assert.Throws<InvalidDataException>(() => LocalToolBroker.WebAction(Json(invalid)));
    }

    [Theory]
    [InlineData("""{"kind":"navigate","url":"a.de"}""", null, "desktop", "web")]
    [InlineData("""{"kind":"launch","target":"notepad"}""", null, "web", "desktop")]
    [InlineData("""{"kind":"launch","target":"localhost:5173"}""", null, null, "web")]
    [InlineData("""{"kind":"launch","target":"calc.exe"}""", null, null, "desktop")]
    [InlineData("""{"kind":"window","windowAction":"focus","windowId":"1"}""", null, "web", "desktop")]
    [InlineData("""{"kind":"click","elementIndex":3}""", "web-4", "desktop", "web")]
    [InlineData("""{"kind":"inspect","x":1,"y":1}""", "web-4", "web", "web")]
    [InlineData("""{"kind":"inspect","x":1,"y":1}""", null, "web", "web")]
    [InlineData("""{"kind":"inspect","x":1,"y":1}""", "a1b2", "web", "desktop")]
    [InlineData("""{"kind":"focus","windowId":"1"}""", null, "web", "desktop")]
    [InlineData("""{"kind":"window","windowAction":"maximize"}""", null, "web", "web")]
    [InlineData("""{"kind":"window","windowAction":"maximize"}""", null, "desktop", "desktop")]
    [InlineData("""{"kind":"window","windowAction":"maximize"}""", null, null, "desktop")]
    [InlineData("""{"kind":"click","elementIndex":3}""", "a1b2", "web", "desktop")]
    [InlineData("""{"kind":"click","elementIndex":3}""", null, "desktop", "desktop")]
    [InlineData("""{"kind":"click","elementIndex":3}""", null, null, "web")]
    // A list is chosen from on both surfaces.
    [InlineData("""{"kind":"select","elementIndex":3,"text":"a"}""", "a1b2", "web", "desktop")]
    [InlineData("""{"kind":"select","elementIndex":3,"text":"a"}""", null, "desktop", "desktop")]
    [InlineData("""{"kind":"select","elementIndex":3,"text":"a"}""", "web-4", "desktop", "web")]
    [InlineData("""{"kind":"select","elementIndex":3,"text":"a"}""", null, null, "web")]
    public void StepsGoToTheSurfaceTheyName(string step, string? observationId, string? current, string expected) =>
        Assert.Equal(expected, LocalToolBroker.SurfaceOf(Json(step), observationId, current));

    [Theory]
    // A bare kind beside the steps only repeats them; with a target of its own it stays and is refused.
    [InlineData("""{"kind":"click","actions":[{"kind":"click","elementIndex":1}]}""", """{"actions":[{"kind":"click","elementIndex":1}]}""")]
    [InlineData("""{"kind":"click","elementIndex":2,"actions":[{"kind":"click","elementIndex":1}]}""", """{"kind":"click","elementIndex":2,"actions":[{"kind":"click","elementIndex":1}]}""")]
    [InlineData("""{"coordinateSpace":"pixels","actions":[{"kind":"click","x":1,"y":2},{"kind":"wait"}]}""", """{"actions":[{"kind":"click","x":1,"y":2,"coordinateSpace":"pixels"},{"kind":"wait"}]}""")]
    [InlineData("""{"actions":[{"kind":"click","elementIndex":1,"observationId":"a","image":true}]}""", """{"actions":[{"kind":"click","elementIndex":1}],"observationId":"a","image":true}""")]
    [InlineData("""{"observationId":"b","actions":[{"kind":"click","elementIndex":1,"observationId":"a"}]}""", """{"observationId":"b","actions":[{"kind":"click","elementIndex":1}]}""")]
    // The mouse button of a click is part of its kind.
    [InlineData("""{"kind":"click","elementIndex":3,"button":"right"}""", """{"kind":"right_click","elementIndex":3}""")]
    [InlineData("""{"actions":[{"kind":"click","elementIndex":3,"button":"middle"}]}""", """{"actions":[{"kind":"middle_click","elementIndex":3}]}""")]
    [InlineData("""{"kind":"double_click","elementIndex":3,"button":"left"}""", """{"kind":"double_click","elementIndex":3}""")]
    [InlineData("""{"kind":"drag","x":1,"y":1,"endX":2,"endY":2,"button":"right"}""", """{"kind":"drag","x":1,"y":1,"endX":2,"endY":2,"button":"right"}""")]
    [InlineData("""{"scope":"window","query":""}""", """{"scope":"window"}""")]
    // Numbers in quotes, texts without them and whole numbers with a decimal point.
    [InlineData("""{"actions":[{"kind":"set_value","text":7,"elementIndex":"8"},{"kind":"set_value","elementIndex":3.0,"text":true},{"kind":"scroll","scrollY":"300","x":"1.5","y":2}]}""",
        """{"actions":[{"kind":"set_value","text":"7","elementIndex":8},{"kind":"set_value","elementIndex":3,"text":"true"},{"kind":"scroll","scrollY":300,"x":1.5,"y":2}]}""")]
    [InlineData("""{"kind":"type","elementIndex":2,"text":"a","submit":"true"}""", """{"kind":"type","elementIndex":2,"text":"a","submit":true}""")]
    [InlineData("""{"kind":"click","elementIndex":"drei"}""", """{"kind":"click","elementIndex":"drei"}""")]
    [InlineData("""{"actions":[{"kind":"wait","seconds":900},{"kind":"wait","seconds":0.4}]}""", """{"actions":[{"kind":"wait","seconds":300},{"kind":"wait","seconds":1}]}""")]
    public void CallsAreReadTheWayTheyAreMeant(string call, string meant) =>
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(meant),
            System.Text.Json.Nodes.JsonNode.Parse(LocalToolBroker.AsMeant(Json(call)).GetRawText())));

    [Fact]
    public void TranslationIsTurnedOffWithoutTouchingOtherSettings()
    {
        var profile = Directory.CreateTempSubdirectory("missum-browser-profile-").FullName;
        try
        {
            var path = Path.Combine(profile, "Default", "Preferences");
            ComputerBrowser.TurnOffTranslation(profile);
            Assert.Equal("""{"translate":{"enabled":false}}""", File.ReadAllText(path));
            File.WriteAllText(path, """{"homepage":"https://a.de","translate":{"enabled":true,"x":1}}""");
            ComputerBrowser.TurnOffTranslation(profile);
            Assert.Equal("""{"homepage":"https://a.de","translate":{"enabled":false,"x":1}}""", File.ReadAllText(path));
            File.WriteAllText(path, "{broken");
            ComputerBrowser.TurnOffTranslation(profile);
            Assert.Equal("{broken", File.ReadAllText(path));
        }
        finally { Directory.Delete(profile, recursive: true); }
    }

    [Fact]
    public void EmptyFieldsCountAsOmitted()
    {
        var call = LocalToolBroker.WithoutEmptyFields(Json("""{"kind":"set_value","elementIndex":3,"text":"","url":"","windowId":"","windowAction":"","arguments":"","key":null,"actions":[]}"""));
        Assert.Equal("""{"kind":"set_value","elementIndex":3,"text":""}""", call.GetRawText());
        LocalToolBroker.ValidateProposal(Proposal("computer.act", call.GetRawText()));
        var batch = LocalToolBroker.WithoutEmptyFields(Json("""{"kind":"","actions":[{"kind":"click","elementIndex":2,"url":""}]}"""));
        Assert.Equal("""{"actions":[{"kind":"click","elementIndex":2}]}""", batch.GetRawText());
        LocalToolBroker.ValidateProposal(Proposal("computer.act", batch.GetRawText()));
        // Two meanings at once stay an error, and inspect on a page names the right tool.
        Assert.ThrowsAny<Exception>(() => LocalToolBroker.ValidateProposal(Proposal("computer.act",
            LocalToolBroker.WithoutEmptyFields(Json("""{"kind":"click","actions":[{"kind":"wait"}]}""")).GetRawText())));
        Assert.Contains("computer.observe", Assert.Throws<InvalidDataException>(() =>
            LocalToolBroker.WebAction(Json("""{"kind":"inspect","elementIndex":3}"""))).Message);
    }

    [Fact]
    public void KeysAcceptCombinations()
    {
        Assert.Equal(("a", "KeyA", 65, (string?)null, 2), ComputerBrowser.ParseKey("ctrl+a"));
        Assert.Equal(("Enter", "Enter", 13, (string?)"\r", 0), ComputerBrowser.ParseKey("Enter"));
        Assert.Equal(("Tab", "Tab", 9, (string?)null, 8), ComputerBrowser.ParseKey("shift+tab"));
        Assert.Equal(("F5", "F5", 116, (string?)null, 0), ComputerBrowser.ParseKey("f5"));
        Assert.Equal(("7", "Digit7", 55, (string?)"7", 0), ComputerBrowser.ParseKey("7"));
        Assert.Null(ComputerBrowser.ParseKey("hyper+a"));
        Assert.Null(ComputerBrowser.ParseKey("zauber"));
    }

    [Fact]
    public void ActionsReportOnlyWhatChanged()
    {
        var before = Page(doc: "d1", url: "http://x/", scrollY: 0, title: "Spiegeln",
            elements: """[{"i":1,"tag":"button","text":"Prüfen"},{"i":7,"tag":"rect","text":"cell=0,6","fill":"#fff","at":[100,50]},{"i":8,"tag":"rect","text":"cell=0,7","fill":"#fff","at":[120,50]}]""",
            graphics: """[{"label":"Gitter","items":[{"shape":"rect","at":[80,50],"fill":"#2563eb","size":[20,20]}]}]""",
            text: "Spiegle die Figur\nNoch nicht geprüft");
        var after = Page(doc: "d1", url: "http://x/", scrollY: 0, title: "Spiegeln",
            elements: """[{"i":1,"tag":"button","text":"Prüfen"},{"i":7,"tag":"rect","text":"cell=0,6","fill":"#2563eb","at":[100,50]},{"i":9,"tag":"button","text":"Weiter"}]""",
            graphics: """[{"label":"Gitter","items":[{"shape":"rect","at":[80,50],"fill":"#2563eb","size":[20,20]},{"shape":"rect","at":[100,50],"fill":"#2563eb","size":[20,20],"i":7}]}]""",
            text: "Spiegle die Figur\nRichtig gespiegelt!");
        var changes = ComputerWebDiff.Changes(before, after)!;
        Assert.Equal(9, changes["added"]![0]!["i"]!.GetValue<int>());
        Assert.Equal("#2563eb", changes["changed"]![0]!["fill"]!.GetValue<string>());
        Assert.Equal(8, changes["removed"]![0]!.GetValue<int>());
        Assert.Single(changes["graphicsAdded"]!.AsArray());
        Assert.Equal("Richtig gespiegelt!", changes["text"]!.GetValue<string>());
        Assert.Equal("Noch nicht geprüft", changes["textRemoved"]!.GetValue<string>());
        Assert.False(changes.ContainsKey("title"));
        Assert.Empty(ComputerWebDiff.Changes(before, before)!);
        // A new document, another address or a scrolled page: the complete state.
        Assert.Null(ComputerWebDiff.Changes(before, Page("d2", "http://x/", 0, "Spiegeln", "[]", "[]", "")));
        Assert.Null(ComputerWebDiff.Changes(before, Page("d1", "http://x/b", 0, "Spiegeln", "[]", "[]", "")));
        Assert.Null(ComputerWebDiff.Changes(before, Page("d1", "http://x/", 400, "Spiegeln", "[]", "[]", "")));
        var visible = ComputerWebDiff.Public(after);
        Assert.False(visible.ContainsKey("doc"));
        Assert.False(visible.ContainsKey("next"));
    }

    [Fact]
    public void BrowserDiscoveryPrefersChromeAndFallsBackToEdge()
    {
        Assert.EndsWith("chrome.exe", ComputerBrowser.FindBrowser(path => path.EndsWith("chrome.exe", StringComparison.OrdinalIgnoreCase)));
        Assert.EndsWith("msedge.exe", ComputerBrowser.FindBrowser(path => path.EndsWith("msedge.exe", StringComparison.OrdinalIgnoreCase)));
        Assert.Null(ComputerBrowser.FindBrowser(_ => false));
    }

    [Fact]
    public void ExplicitBrowsersOnTheDesktopOpenInANewWindowOfTheDefaultBrowser()
    {
        const string chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        var url = ComputerAppRecognizer.ResolveLaunch("https://example.com", null, defaultBrowser: () => chrome);
        Assert.Equal(chrome, url.FileName);
        Assert.Equal("--new-window https://example.com", url.Arguments);
        var browser = ComputerAppRecognizer.ResolveLaunch("Browser", "https://example.com/a b", defaultBrowser: () => chrome);
        Assert.Equal("--new-window \"https://example.com/a b\"", browser.Arguments);
        Assert.Equal("--new-window", ComputerAppRecognizer.ResolveLaunch("chrome", null, defaultBrowser: () => null).Arguments);
        Assert.True(ComputerAppRecognizer.ResolveLaunch("https://example.com", null, defaultBrowser: () => null).UseShellExecute);
    }

    // Forty unchanged controls besides the ones under test: a small change of a real page.
    private static JsonObject Page(string doc, string url, int scrollY, string title, string elements, string graphics, string text) => new()
    {
        ["url"] = url, ["title"] = title, ["headings"] = new JsonArray(),
        ["elements"] = new JsonArray([.. JsonNode.Parse(elements)!.AsArray().Select(static item => item!.DeepClone()),
            .. Enumerable.Range(100, 40).Select(static index => (JsonNode)new JsonObject { ["i"] = index, ["tag"] = "a", ["text"] = "Kapitel " + index, ["href"] = "http://x/k" + index })]),
        ["graphics"] = JsonNode.Parse(graphics), ["text"] = text, ["textTruncated"] = false,
        ["scroll"] = new JsonObject { ["y"] = scrollY, ["viewport"] = 800, ["height"] = 2000 },
        ["moreAbove"] = scrollY > 0, ["moreBelow"] = true, ["doc"] = doc, ["next"] = 10,
    };


    private static ToolProposal Proposal(string name, string arguments, ToolRiskClass? risk = null) =>
        new("proposal-computer", "run-computer", name, Json(arguments), risk ?? (name == "computer.observe" ? ToolRiskClass.ReadOnly : ToolRiskClass.LocalMutation),
            "Computer-Use ausführen", DateTimeOffset.UtcNow.AddMinutes(5));

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
