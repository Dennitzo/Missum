using Missum.Ai.Contracts;
using Missum.Core.Extensions;

namespace Missum.Core.Company;

/// <summary>
/// Model tools of the mode „Unternehmen“ as the app executes them against the company of the session's project
/// folder. The definitions live in <see cref="CompanyToolContracts"/>, which the Missum AI Server offers as fixed
/// tools: the company reads, plans, sets goals, gives orders to its projects (company.delegate) and documents; it
/// writes and runs nothing itself.
/// </summary>
public static class CompanyTools
{
    public const string ActionId = "builtin.company/run";
    public const string Prefix = CompanyToolContracts.Prefix;
    public const string Status = CompanyToolContracts.Status;
    public const string Overview = CompanyToolContracts.Overview;
    public const string Goals = CompanyToolContracts.Goals;
    public const string Log = CompanyToolContracts.Log;
    public const string Site = CompanyToolContracts.Site;
    public const string CreateProject = CompanyToolContracts.CreateProject;
    public const string Delegate = CompanyToolContracts.Delegate;

    public static bool IsCompanyTool(string? name) => CompanyToolContracts.IsCompanyTool(name);

    /// <summary>The tools as extension descriptors (validation of proposals, dynamic offering for an older server).</summary>
    public static IReadOnlyList<ExtensionToolDescriptor> All { get; } = [.. CompanyToolContracts.All.Select(static tool =>
        new ExtensionToolDescriptor(ActionId, tool.Name, tool.Description, tool.InputSchema.Clone(), tool.TimeoutSeconds, tool.MaximumOutputBytes,
            tool.RiskClass switch
            {
                ToolRiskClass.ReadOnly => ExtensionToolRiskClass.ReadOnly,
                ToolRiskClass.LocalMutation => ExtensionToolRiskClass.LocalMutation,
                _ => ExtensionToolRiskClass.Process,
            }))];

    public static ExtensionToolDescriptor Get(string name) => All.Single(tool => tool.ModelToolName == name);
}
