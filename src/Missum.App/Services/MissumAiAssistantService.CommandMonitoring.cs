using Missum.Ai.Client;
using Missum.Ai.Contracts;
using Missum.Core.Coding;
using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class MissumAiAssistantService
{
    // Running monitored tools by proposal id, which is also the id of their tool step.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BackgroundProcessMonitor> _processMonitors = new(StringComparer.Ordinal);

    /// <summary>Ends one background process for the user; its run goes on. False when it no longer runs here.</summary>
    internal async Task<bool> StopBackgroundProcessAsync(string stepId, string tool)
    {
        if (_processMonitors.TryGetValue(stepId, out var monitor))
        {
            await monitor.StopByUserAsync().ConfigureAwait(false);
            return true;
        }
        if (tool != BackgroundProcessTools.ImageTool) return false;
        // Not a process of this PC: the gateway draws images itself and knows them by the same id.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = await connection.CreateClientAsync(baseAddressOverride: null,
            ensureProfileNativeRuntime: false, timeout.Token).ConfigureAwait(false);
        if (stepId.EndsWith(DirectImageStepSuffix, StringComparison.Ordinal))
        {
            // "Bild erstellen" from the plus menu has no agent: the image is the whole run.
            await client.CancelRunAsync(stepId[..^DirectImageStepSuffix.Length], timeout.Token).ConfigureAwait(false);
            return true;
        }
        return await client.StopProcessAsync(stepId, BackgroundProcessMonitor.UserStoppedReason, timeout.Token).ConfigureAwait(false);
    }

    private const string DirectImageStepSuffix = ":worker:" + BackgroundProcessTools.ImageTool;

    /// <summary>State of a finished server tool step; an image that was stopped on purpose did not fail.</summary>
    internal static string ServerToolStatus(System.Text.Json.JsonElement data) =>
        !data.TryGetProperty("success", out var success) || success.ValueKind != System.Text.Json.JsonValueKind.False ? "completed"
        : StringProperty(data, "errorCode") == "image.stopped" ? "cancelled" : "failed";

    /// <summary>
    /// Executes a detachable client tool (see <see cref="BackgroundProcessTools"/>) under process supervision:
    /// a bounded progress heartbeat reaches the gateway at least every five seconds, and the gateway's stop
    /// request (delivered only in the progress response) cancels exactly this tool.
    /// </summary>
    private async Task<ClientToolResult> ExecuteMonitoredToolAsync(MissumAiClient client, MissumAiRunRecord localRun,
        RunEvent item, ToolProposal proposal, Func<CodingCommandProgress, Task>? commandProgress,
        CodingRunEvidenceStore? evidenceStore, string? researchActorAgentId, CancellationToken cancellationToken)
    {
        // The stop token owns only this local tool. A model decision to stop a
        // process must never cancel the conversation or its SSE stream.
        await using var monitor = new BackgroundProcessMonitor(proposal.ProposalId, proposal.Name,
            (progress, token) => client.SubmitClientToolProgressAsync(item.RunId, progress, token),
            exception => RunDiagnostic(logger, item.RunId, "background tool progress upload deferred", exception));
        using var toolCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, monitor.StopToken);
        _processMonitors[proposal.ProposalId] = monitor;
        monitor.Start(cancellationToken);
        async Task ObserveAsync(CodingCommandProgress progress)
        {
            monitor.Observe(progress);
            if (commandProgress is not null) await commandProgress(progress).ConfigureAwait(false);
            await monitor.UploadIfDueAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            return await toolBroker.ExecuteForAgentAsync(proposal, localRun.SessionId, localRun.AssistantMessageId,
                codingWorkspacePath: _codingWorkspaces.GetValueOrDefault(item.RunId) ?? localRun.WorkspacePath,
                commandProgress: ObserveAsync, evidenceStore: evidenceStore, runAction: localRun.Action,
                gatewayOverride: client.BaseAddress, cancellationToken: toolCancellation.Token,
                researchActorAgentId: researchActorAgentId,
                computerUseEnabled: AllowsComputerTools(localRun),
                computerToolsAllowed: AllowsComputerTools(localRun)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (monitor.StopRequested && !cancellationToken.IsCancellationRequested)
        {
            // The executors close the owned process job or sandbox container before
            // propagating this tool-only cancellation.
            return monitor.StoppedResult();
        }
        finally { _processMonitors.TryRemove(new(proposal.ProposalId, monitor)); }
    }
}
