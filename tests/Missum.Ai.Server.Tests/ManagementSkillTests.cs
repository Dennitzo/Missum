using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Company;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class ManagementSkillTests
{
    private static RunRequest Request(string? workflow, params string[] capabilities) => new(MissumAiProtocol.Version, RunMode.Coding,
        [new("user", [new("text", "Plane den nächsten Schritt der Firma.")])], ClientCapabilities: ["coding", .. capabilities],
        CodingOptions: new(WorkspacePath: "C:/firma"), WorkflowProfile: workflow);

    [Fact]
    public void ManagementProfileAddsInstructionsAndCompanyTools()
    {
        var request = Request(ManagementSkill.Profile, CompanyToolNames.Capability);
        RunRequestValidator.Validate(request);
        var tools = new AgentToolCatalog().GetAvailableTools(request);
        foreach (var name in CompanyToolNames.All) Assert.Contains(tools, tool => tool.Name == name && !tool.ServerSide);
        Assert.DoesNotContain(tools, tool => tool.Name == CompanyToolNames.SiteBuild);
        var messages = RunProcessor.CreateInitialMessages(request, "coding", tools.Select(static tool => tool.Name).ToArray());
        Assert.Contains(messages, message => message.Role == "system" && message.Content!.StartsWith("MISSUM_MANAGEMENT_SKILL_V1", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Content!.StartsWith("MISSUM_COMPANY_TASK_V1", StringComparison.Ordinal));
        Assert.Contains("company.layout", ManagementSkill.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void ScienceTaskRunsKeepTheirProfileAndGetCompanyToolsThroughTheCapability()
    {
        var request = Request(ScienceSkill.Profile, CompanyToolNames.Capability);
        RunRequestValidator.Validate(request);
        var tools = new AgentToolCatalog().GetAvailableTools(request).Select(static tool => tool.Name).ToArray();
        Assert.Contains(CompanyToolNames.Task, tools);
        Assert.Contains(ClientToolNames.SciencePublicationBuild, tools);
        var messages = RunProcessor.CreateInitialMessages(request, "coding", tools);
        Assert.Contains(messages, message => message.Content!.StartsWith("MISSUM_COMPANY_TASK_V1", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.Content!.StartsWith("MISSUM_SCIENCE_SKILL_V1", StringComparison.Ordinal));
    }

    [Fact]
    public void SiteToolsNeedTheSiteCapabilityAndOrdinaryRunsSeeNoCompanyTools()
    {
        var website = new AgentToolCatalog().GetAvailableTools(Request(null, CompanyToolNames.Capability, CompanyToolNames.SiteCapability)).Select(static tool => tool.Name).ToArray();
        Assert.Contains(CompanyToolNames.SiteBuild, website);
        Assert.Contains(CompanyToolNames.SiteCheck, website);
        var ordinary = new AgentToolCatalog().GetAvailableTools(Request(null)).Select(static tool => tool.Name).ToArray();
        Assert.DoesNotContain(ordinary, name => name.StartsWith("company.", StringComparison.Ordinal));
        Assert.True(AgentToolCatalog.IsReservedToolName("company.anything"));
    }

    [Fact]
    public void LayoutArgumentsMustCarryValidJsonQueries()
    {
        var catalog = new AgentToolCatalog();
        var tool = catalog.GetAvailableTools(Request(ManagementSkill.Profile, CompanyToolNames.Capability)).Single(item => item.Name == CompanyToolNames.Layout);
        catalog.Validate(tool, JsonDocument.Parse("""{"aktion":"anlegen","ziel":"modul","datenquelle":"{\"quelle\":\"aufgabe\"}"}""").RootElement);
        Assert.Throws<ArgumentException>(() => catalog.Validate(tool, JsonDocument.Parse("""{"aktion":"anlegen","ziel":"modul","datenquelle":"{kaputt"}""").RootElement));
        Assert.Throws<ArgumentException>(() => catalog.Validate(tool, JsonDocument.Parse("""{"aktion":"anlegen"}""").RootElement));
    }
}
