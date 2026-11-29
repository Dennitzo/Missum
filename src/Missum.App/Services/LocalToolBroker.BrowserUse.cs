using Missum.Ai.Contracts;
using Missum.Core.Extensions;

namespace Missum.App.Services;

public sealed partial class LocalToolBroker
{
    /// <summary>
    /// Runs <c>browser.use</c>: the browser-use agent drives a real Chrome or Edge with the model loaded in the
    /// local Missum AI runtime.
    /// </summary>
    private async Task<ClientToolResult> ExecuteBrowserUseAsync(ToolProposal proposal, Guid sessionId, string? codingWorkspacePath,
        string? researchActorAgentId, CancellationToken cancellationToken)
    {
        if (researchActorAgentId is not null)
            throw new UnauthorizedAccessException("Browser-Use ist für Recherche-Teilagenten nicht freigegeben.");
        ValidateProposal(proposal, extensionTool: BuiltInExtensionCatalog.Tools.Single(tool => tool.ModelToolName == proposal.Name));
        var request = BrowserUseRequest.Parse(proposal.Arguments);
        var outcome = await BrowserUseTool.ExecuteAsync(request, connection.SelectedModel, cancellationToken).ConfigureAwait(false);
        var payload = new
        {
            success = outcome.Success,
            status = outcome.Status,
            result = outcome.Result,
            error = outcome.Error,
            steps = outcome.Steps,
            urls = outcome.Urls,
            model = outcome.Model,
            browser = outcome.Browser,
            mode = outcome.Mode,
            finalUrl = outcome.FinalUrl,
            actions = outcome.Actions,
        };
        return outcome.Success
            ? Result(proposal, "completed", payload)
            : Result(proposal, "failed", payload, "client.browser_use_failed", outcome.Error);
    }
}
