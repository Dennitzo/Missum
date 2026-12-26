using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    private readonly ComputerUseOwner _computerUse = new();

    /// <summary>
    /// Takes the computer for a Computer-Use call, or tells why it is not free. Every other tool of a run gives the
    /// computer back.
    /// </summary>
    internal async Task<string?> ComputerUseRefusalAsync(string runId, RunRequest request, string toolName, CancellationToken cancellationToken)
    {
        if (!ComputerUseTools.Contains(toolName))
        {
            _computerUse.Release(runId);
            return null;
        }
        while (_computerUse.Take(runId) is { } owner)
        {
            if (!await HasLeftComputerAsync(owner, cancellationToken).ConfigureAwait(false))
                return await DescribeComputerInUseAsync(runId, request, owner, cancellationToken).ConfigureAwait(false);
            _computerUse.Release(owner);
        }
        return null;
    }

    /// <summary>Whether the agent that has the computer can no longer act: its run is over, or it pauses for another session.</summary>
    private async Task<bool> HasLeftComputerAsync(string runId, CancellationToken cancellationToken)
    {
        if (await _repository.IsTerminalStateAsync(runId, cancellationToken).ConfigureAwait(false)) return true;
        if (!await _repository.IsPauseRequestedAsync(runId, cancellationToken).ConfigureAwait(false)) return false;
        // The app may still carry out the last step of a paused agent.
        var checkpoint = await _repository.GetCheckpointAsync(runId, cancellationToken).ConfigureAwait(false);
        return checkpoint?.PendingProposalId is not { } pending
            || await _repository.GetClientToolResultAsync(pending, cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<string> DescribeComputerInUseAsync(string runId, RunRequest request, string ownerRunId, CancellationToken cancellationToken)
    {
        var owner = (await _repository.GetRequestAsync(ownerRunId, cancellationToken).ConfigureAwait(false))?.Subagent;
        var sameSession = (owner?.ParentRunId ?? ownerRunId) == (request.Subagent?.ParentRunId ?? runId);
        var name = !sameSession ? "einem Agenten einer anderen Sitzung" : owner is null ? "dem Hauptagenten"
            : await DescribeSubagentAsync(ownerRunId, cancellationToken).ConfigureAwait(false);
        return $"Computer-Use wird gerade von {name} verwendet. Maus, Tastatur und Browser kann nur ein Agent zur selben Zeit bedienen; "
            + "dieser Aufruf wurde nicht ausgeführt. " + (sameSession && request.Subagent is null
                ? "Arbeite ohne Computer-Use weiter oder hole zuerst sein Ergebnis mit subagent.wait ab; danach ist Computer-Use frei."
                : "Erledige zuerst die Teile deiner Aufgabe, die ohne Computer-Use gehen, und versuche es danach erneut. "
                    + (request.Subagent is null ? "Bleibt es belegt, nenne in deiner Antwort, was dadurch offen ist."
                        : "Bleibt es belegt, nenne in deinem Bericht, was dadurch offen ist."));
    }

    /// <summary>A refused Computer-Use call is a failed step with its reason, in the chat as well as in a subagent's tab.</summary>
    private async Task ReportComputerInUseAsync(string runId, string stepId, LmToolCall call, string message, CancellationToken cancellationToken)
    {
        await _repository.AppendEventAsync(runId, RunEventTypes.ServerToolStarted,
            new { tool = call.Name, toolCallId = stepId, callId = stepId, arguments = call.Arguments }, cancellationToken).ConfigureAwait(false);
        await _repository.AppendEventAsync(runId, RunEventTypes.ServerToolCompleted, new
        {
            tool = call.Name, toolCallId = stepId, callId = stepId, success = false,
            errorCode = ComputerInUseException.ErrorCode, errorMessage = message,
            result = new { error = message, errorCode = ComputerInUseException.ErrorCode },
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a tool result behind the other results of its turn: a picture or note that came with an earlier result of the
    /// same turn follows after all of them, because chat templates expect the results of one turn together.
    /// </summary>
    internal static void AddToolResult(List<LmChatMessage> messages, LmChatMessage result)
    {
        var index = messages.Count;
        while (index > 0 && messages[index - 1].Role == "user") index--;
        messages.Insert(index > 0 && messages[index - 1].Role == "tool" ? index : messages.Count, result);
    }
}
