using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    private const int StatusTailLines = 5;
    private const int StatusTailCharacters = 800;
    private const int DetailTailLines = 40;
    private const int DetailTailCharacters = 8_000;

    /// <summary>
    /// Builds the final model message for a detached process exactly like a synchronous result:
    /// the working state observes the ORIGINAL operation identity (never the interim receipt),
    /// the receipt is bounded/deduplicated like any coding result and replaces the running slot
    /// through the deferred-result form.
    /// </summary>
    internal static (LmChatMessage Message, CodingWorkingState? WorkingState) ProjectBackgroundResult(string runId,
        BackgroundProcessCheckpoint process, ClientToolResult result, CodingWorkingState? workingState, bool isCoding,
        IReadOnlyList<LmChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(result);
        var rawResult = SerializeClientToolResult(result);
        var call = process.Call;
        if (workingState is not null)
            workingState = CodingWorkingStateReducer.ObserveToolResult(workingState,
                WithOperationIdentity(runId, "main", process.Round, process.Ordinal, call), rawResult);
        var projected = LeanResultProjection.Apply(rawResult, call.Name);
        if (isCoding) projected = CodingLoopGuard.BoundToolResult(projected, call.Name);
        if (isCoding) projected = CodingReadDeduplicator.Apply(messages, call, projected);
        return (CommandMonitoringPolicy.DeferredResult(call, projected), workingState);
    }

    /// <summary>
    /// Whether an undelivered result is ready, and which processes really still run. A process whose
    /// stop is already requested ends by itself and does not hold back the final answer.
    /// </summary>
    private async Task<(bool Finished, IReadOnlyList<BackgroundProcessCheckpoint> Running)> InspectBackgroundAsync(string runId,
        IReadOnlyList<BackgroundProcessCheckpoint> processes, CancellationToken cancellationToken)
    {
        var finished = false;
        var running = new List<BackgroundProcessCheckpoint>();
        foreach (var process in processes.Where(static item => !item.Delivered))
        {
            if (await _repository.GetClientToolResultAsync(process.ProposalId, cancellationToken).ConfigureAwait(false) is not null)
                finished = true;
            else if (!(await _repository.GetClientToolStopAsync(runId, process.ProposalId, cancellationToken).ConfigureAwait(false)).StopRequested)
                running.Add(process);
        }
        return (finished, running);
    }

    internal async Task<AgentToolExecutionResult> ExecuteProcessToolAsync(string toolName, JsonElement arguments,
        string runId, IReadOnlyList<BackgroundProcessCheckpoint> processes, CancellationToken cancellationToken)
    {
        var processId = arguments.TryGetProperty("processId", out var idValue) && idValue.ValueKind == JsonValueKind.String
            ? idValue.GetString() : null;
        if (toolName == BackgroundProcessPolicy.WaitTool)
        {
            // The caller suspends the run after this batch when undelivered processes remain;
            // a finished, undelivered process is delivered right away without suspension.
            var waiting = processes.Where(static item => !item.Delivered).ToArray();
            return ProcessToolResult(new
            {
                waiting = waiting.Length > 0,
                processIds = waiting.Select(static item => item.ProposalId).ToArray(),
                commands = waiting.Select(static item => item.Summary).ToArray(),
                message = waiting.Length > 0
                    ? "Missum wartet nach diesem Zug, bis ein Hintergrundprozess endet, und setzt dann automatisch mit dessen Endergebnis fort. "
                        + "Weitere Warte- oder Abfragebefehle sind nicht nötig."
                    : "Dieser Lauf hat keine laufenden Hintergrundprozesse; es gibt nichts zu warten. Setze die Arbeit fort.",
            });
        }
        if (toolName == BackgroundProcessPolicy.StatusTool && processId is null)
        {
            var listed = new List<object>();
            foreach (var item in processes)
                listed.Add(await DescribeProcessAsync(runId, item, detailed: false, cancellationToken).ConfigureAwait(false));
            var running = 0;
            foreach (var item in processes)
                if (!item.Delivered && await _repository.GetClientToolResultAsync(item.ProposalId, cancellationToken).ConfigureAwait(false) is null)
                    running++;
            return ProcessToolResult(new
            {
                processes = listed,
                runningCount = running,
                finishedCount = processes.Count - running,
                message = processes.Count == 0
                    ? "Dieser Lauf hat keine Hintergrundprozesse."
                    : running > 0
                        ? "Endergebnisse liefert Missum automatisch. Zum Warten process.wait aufrufen, statt wiederholt abzufragen."
                        : "Alle Hintergrundprozesse sind beendet; ihre Endergebnisse liefert Missum automatisch.",
            });
        }
        var process = processes.LastOrDefault(item => string.Equals(item.ProposalId, processId, StringComparison.Ordinal));
        if (process is null)
            return ProcessToolFailure("process.unknown", "Kein Hintergrundprozess dieses Laufs hat diese processId. "
                + "Verwende eine processId aus process.status oder einem Hintergrundbeleg.",
                processes.Select(static item => item.ProposalId).ToArray());
        switch (toolName)
        {
            case BackgroundProcessPolicy.StatusTool:
                return ProcessToolResult(new { process = await DescribeProcessAsync(runId, process, detailed: true, cancellationToken).ConfigureAwait(false) });
            case BackgroundProcessPolicy.OutputTool:
                return ProcessToolResult(await ReadProcessOutputAsync(runId, process, arguments, cancellationToken).ConfigureAwait(false));
            case BackgroundProcessPolicy.StopTool:
            {
                var finished = await _repository.GetClientToolResultAsync(process.ProposalId, cancellationToken).ConfigureAwait(false);
                if (finished is not null)
                    return ProcessToolResult(new
                    {
                        processId = process.ProposalId, stopRequested = false, state = ProcessState(finished),
                        message = "Der Prozess ist bereits beendet. Sein Endergebnis liefert Missum automatisch; kein Stopp nötig.",
                    });
                var reason = arguments.GetProperty("reason").GetString()!;
                var requested = await _repository.RequestClientToolStopAsync(runId, process.ProposalId, reason, cancellationToken).ConfigureAwait(false);
                var stop = await _repository.GetClientToolStopAsync(runId, process.ProposalId, cancellationToken).ConfigureAwait(false);
                return ProcessToolResult(new
                {
                    processId = process.ProposalId, stopRequested = requested || stop.StopRequested, stopReason = stop.Reason,
                    message = requested
                        ? "Stopp angefordert. Missum beendet den Prozess samt Kindprozessen und liefert den tatsächlichen Abbruchbeleg automatisch als Endergebnis."
                        : stop.StopRequested
                            ? "Der Stopp ist bereits angefordert; der Abbruchbeleg folgt automatisch."
                            : "Der Stopp konnte nicht angefordert werden, weil der Prozess oder Lauf nicht mehr aktiv ist.",
                });
            }
            default:
                throw new InvalidOperationException("Unbekanntes Prozesswerkzeug: " + toolName);
        }
    }

    private async Task<object> DescribeProcessAsync(string runId, BackgroundProcessCheckpoint process, bool detailed,
        CancellationToken cancellationToken)
    {
        var result = await _repository.GetClientToolResultAsync(process.ProposalId, cancellationToken).ConfigureAwait(false);
        var progress = await _repository.GetClientToolProgressAsync(runId, process.ProposalId, cancellationToken).ConfigureAwait(false);
        if (progress is { Revision: <= 0 }) progress = null;
        var stop = await _repository.GetClientToolStopAsync(runId, process.ProposalId, cancellationToken).ConfigureAwait(false);
        var state = result is null ? "running" : ProcessState(result);
        // An image reports only changes of its state, so its last report is no measure of its runtime.
        var elapsed = progress is not null && result is null && process.Call.Name != ImageJobService.ToolName
            ? progress.ElapsedMilliseconds / 1000
            : (long)Math.Max(0, ((process.DeliveredAt ?? DateTimeOffset.UtcNow) - process.StartedAt).TotalSeconds);
        var final = result is null ? default : CodingWorkingStateReducer.Unwrap(result.Result);
        var stdout = result is null ? progress?.Stdout : Text(final, "stdout");
        var stderr = result is null ? progress?.Stderr : Text(final, "stderr");
        var lines = detailed ? DetailTailLines : StatusTailLines;
        var characters = detailed ? DetailTailCharacters : StatusTailCharacters;
        if (!detailed)
            return new
            {
                processId = process.ProposalId, tool = process.Call.Name, command = process.Summary, state,
                elapsedSeconds = elapsed, exitCode = result is null ? null : CodingWorkingStateReducer.Integer(final, "exitCode"),
                stopRequested = stop.StopRequested ? true : (bool?)null,
                outputTail = Tail(string.Join('\n', new[] { stdout, stderr }.Where(static text => !string.IsNullOrWhiteSpace(text))), lines, characters),
            };
        return new
        {
            processId = process.ProposalId, tool = process.Call.Name, command = process.Summary, state,
            startedAt = process.StartedAt, elapsedSeconds = elapsed,
            exitCode = result is null ? null : CodingWorkingStateReducer.Integer(final, "exitCode"),
            resultDelivered = process.Delivered,
            stopRequested = stop.StopRequested, stopReason = stop.Reason,
            cpuSeconds = progress?.CpuMilliseconds is { } cpu ? Math.Round(cpu / 1000, 1) : (double?)null,
            workingSetBytes = progress?.WorkingSetBytes,
            outputCharacters = progress?.OutputCharacters,
            secondsSinceLastOutput = progress?.LastOutputElapsedMilliseconds is { } lastOutput
                ? (progress.ElapsedMilliseconds - lastOutput) / 1000 : (long?)null,
            stdoutTail = Tail(stdout, lines, characters),
            stderrTail = Tail(stderr, lines, characters),
            outputHint = "Vollständige Ausgabe mit process.output; nach dem Ende liefert Missum das Endergebnis automatisch.",
        };
    }

    private async Task<object> ReadProcessOutputAsync(string runId, BackgroundProcessCheckpoint process, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var stream = arguments.TryGetProperty("stream", out var streamValue) && streamValue.ValueKind == JsonValueKind.String
            ? streamValue.GetString()! : "both";
        int? maximum = arguments.TryGetProperty("maximumCharacters", out var maximumValue) && maximumValue.TryGetInt32(out var parsed)
            ? parsed : null;
        var result = await _repository.GetClientToolResultAsync(process.ProposalId, cancellationToken).ConfigureAwait(false);
        string? stdout, stderr;
        string? finalResult = null;
        bool partial;
        if (result is null)
        {
            var progress = await _repository.GetClientToolProgressAsync(runId, process.ProposalId, cancellationToken).ConfigureAwait(false);
            if (progress is { Revision: <= 0 }) progress = null;
            stdout = progress?.Stdout ?? string.Empty;
            stderr = progress?.Stderr ?? string.Empty;
            partial = progress?.Truncated == true;
        }
        else
        {
            var final = CodingWorkingStateReducer.Unwrap(result.Result);
            stdout = Text(final, "stdout");
            stderr = Text(final, "stderr");
            partial = false;
            // Structured process tools (Lean, numerics, builds) report their output as data.
            if (stdout is null && stderr is null) finalResult = LeanResultProjection.Apply(SerializeClientToolResult(result), process.Call.Name);
        }
        var stdoutCut = Cut(stream is "stdout" or "both" ? stdout : null, maximum, out var stdoutTruncated);
        var stderrCut = Cut(stream is "stderr" or "both" ? stderr : null, maximum, out var stderrTruncated);
        var resultCut = Cut(finalResult, maximum, out var resultTruncated);
        return new
        {
            processId = process.ProposalId, tool = process.Call.Name, command = process.Summary,
            state = result is null ? "running" : ProcessState(result),
            source = result is null ? "progress" : "finalResult",
            complete = result is not null && !stdoutTruncated && !stderrTruncated && !resultTruncated,
            stdout = stdoutCut, stderr = stderrCut, finalResultJson = resultCut,
            limitedToTail = stdoutTruncated || stderrTruncated || resultTruncated ? true : (bool?)null,
            clientTruncated = partial ? true : (bool?)null,
            message = result is null
                ? "Zwischenstand des laufenden Prozesses (zuletzt gemeldeter Ausschnitt). Das Endergebnis liefert Missum automatisch."
                : "Ausgabe des beendeten Prozesses.",
        };
    }

    private static string ProcessState(ClientToolResult result)
    {
        if (result.Status != "completed") return "failed";
        return CodingWorkingStateReducer.IsFailedResult(result.Result) ? "failed" : "completed";
    }

    private static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static string? Tail(string? text, int lines, int characters)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var trimmed = text.TrimEnd('\r', '\n');
        var start = trimmed.Length;
        for (var count = 0; count < lines && start > 0; count++)
        {
            var previous = trimmed.LastIndexOf('\n', start - 1);
            start = previous < 0 ? 0 : previous;
            if (previous < 0) break;
        }
        var tail = trimmed[start..].TrimStart('\r', '\n');
        return tail.Length <= characters ? tail : "…" + tail[^characters..];
    }

    private static string? Cut(string? text, int? maximum, out bool truncated)
    {
        truncated = text is not null && maximum is { } limit && text.Length > limit;
        return truncated ? text![^maximum!.Value..] : text;
    }

    // Process state is nested under processes/process: an observed failed process is data,
    // not a failed invocation of the status tool itself (CodingWorkingStateReducer.IsFailedResult).
    private static AgentToolExecutionResult ProcessToolResult(object payload) =>
        new(JsonSerializer.SerializeToElement(payload, MissumAiProtocol.CreateJsonOptions()), []);

    private static AgentToolExecutionResult ProcessToolFailure(string code, string message, string[] knownProcessIds) =>
        new(JsonSerializer.SerializeToElement(new { status = "failed", errorCode = code, message, knownProcessIds },
            MissumAiProtocol.CreateJsonOptions()), [], Succeeded: false, ErrorCode: code, ErrorMessage: message);
}
