using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ScienceMediaToolSelectionTests
{
    [Fact]
    public void ScientificWebResearchCanInspectAndAnalyzeItsFigures()
    {
        var tools = MissumAiAssistantService.GetAllowedServerTools(PromptTriggerAction.WebSearch,
            "Prüfe die Diagramme der Simulation.", ChatMode.ClaudeScience);

        Assert.Equal(["web.search", "web.fetch", "media.inspect", "media.analyze"], tools);
        Assert.DoesNotContain("image.generate", tools);
        Assert.DoesNotContain("speech.synthesize", tools);
    }

    [Fact]
    public void WebSearchNoLongerNarrowsTheServerTools()
    {
        // The web search chip adds research; it never takes the run's other server tools away.
        Assert.Equal(MissumAiAssistantService.ChatGptServerTools, MissumAiAssistantService.GetAllowedServerTools(
            PromptTriggerAction.WebSearch, "Vergleiche die Quellen.", ChatMode.General));
        Assert.Contains("image.generate", MissumAiAssistantService.GetAllowedServerTools(
            PromptTriggerAction.WebSearch, "Vergleiche die Quellen.", ChatMode.Coding));
    }

    [Fact]
    public void AutomaticScientificResearchAlreadyIncludesVisualAnalysis()
    {
        var tools = MissumAiAssistantService.GetAllowedServerTools(null,
            "Prüfe die Diagramme der Simulation.", ChatMode.ClaudeScience);

        Assert.Contains("media.inspect", tools);
        Assert.Contains("media.analyze", tools);
    }

}
