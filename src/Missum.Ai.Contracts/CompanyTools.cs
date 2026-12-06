namespace Missum.Ai.Contracts;

/// <summary>
/// Tools of the mode „Unternehmensführung“. They are client tools executed by the app against the company
/// record and are offered whenever a run carries the client capability <see cref="Capability"/>, so they are
/// available in management planning runs as well as in Codex and Science task runs of the company.
/// </summary>
public static class CompanyToolNames
{
    public const string Capability = "company";
    /// <summary>Website task runs additionally get the deterministic site generator and checks.</summary>
    public const string SiteCapability = "company.site";
    public const string ManagementProfile = "management-v1";

    public const string Find = "company.find";
    public const string Show = "company.show";
    public const string Decide = "company.decide";
    public const string Initiative = "company.initiative";
    public const string Task = "company.task";
    public const string Learn = "company.learn";
    public const string Ask = "company.ask";
    public const string PublishRequest = "company.publish_request";
    public const string Layout = "company.layout";
    /// <summary>Approved projects of the modes (ChatGPT, Codex, Science, Meetings) with the company's sessions; new projects by autonomy.</summary>
    public const string Projects = "company.projects";
    public const string SiteBuild = "site.build";
    public const string SiteCheck = "site.check";

    public static IReadOnlyList<string> All { get; } = [Find, Show, Decide, Initiative, Task, Learn, Ask, PublishRequest, Layout, Projects];

    public static IReadOnlyList<string> SiteTools { get; } = [SiteBuild, SiteCheck];

    public static bool IsCompanyTool(string? name) => name is not null && (All.Contains(name, StringComparer.Ordinal) || SiteTools.Contains(name, StringComparer.Ordinal));

    public static ToolRiskClass RiskOf(string name) => name switch
    {
        Find or Show or SiteCheck => ToolRiskClass.ReadOnly,
        Projects => ToolRiskClass.LocalMutation,
        _ => ToolRiskClass.LocalMutation,
    };
}
