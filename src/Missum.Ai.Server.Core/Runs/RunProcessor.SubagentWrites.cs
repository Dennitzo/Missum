using Missum.Ai.Contracts;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    /// <summary>
    /// Refusal of a file change that would collide with an editing subagent, or null. In parallel the first write of
    /// such a subagent claims the file until it ends; reading stays free, and the main agent's own writes claim nothing.
    /// Commands are not covered, which their descriptions say. document.create only writes documents of the session
    /// (its reference is a plain file name or a document ID), never a workspace file.
    /// </summary>
    private async Task<string?> SubagentWriteRefusalAsync(string runId, RunRequest request, string toolName, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (toolName is not (ClientToolNames.CodingWrite or ClientToolNames.CodingEdit or ClientToolNames.CodingUndo)) return null;
        var relation = request.Subagent;
        var mainRunId = relation?.ParentRunId ?? runId;
        var path = arguments.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
        var workspace = request.CodingOptions?.WorkspacePath ?? request.WorkspacePath;
        var file = path is null ? null : SubagentCoordinator.NormalizePath(workspace, path);
        // Naming the project folder itself resets everything, just like no path.
        if (toolName == ClientToolNames.CodingUndo && file == SubagentCoordinator.NormalizePath(workspace, ".")) file = null;
        if (file is not null)
        {
            var owner = toolName == ClientToolNames.CodingUndo ? _subagents.WriterWithin(mainRunId, file, runId)
                : relation is { Placement: SubagentPlacement.Parallel } && IsEditing(relation) ? _subagents.ClaimWrite(mainRunId, file, runId)
                : _subagents.WriterOf(mainRunId, file, runId);
            return owner is null ? null : $"'{path}' wird gerade von {await DescribeSubagentAsync(owner, cancellationToken).ConfigureAwait(false)} "
                + "bearbeitet und wurde nicht verändert. Lesen ist erlaubt. " + (relation is null
                    ? "Arbeite an anderen Dateien weiter oder hole zuerst sein Ergebnis mit subagent.wait ab."
                    : "Bearbeite nur deine eigenen Schreibpfade und nenne die nötige Änderung an dieser Datei in deinem Bericht.");
        }
        if (toolName != ClientToolNames.CodingUndo) return null;
        if (relation is not null)
            return "Ein Subagent darf nicht alle Änderungen des Projektordners zurücksetzen, weil andere Agenten darin arbeiten. Nenne mit path genau eine deiner Dateien.";
        foreach (var (child, childRequest) in await _repository.GetSubagentRunsAsync(runId, activeOnly: true, cancellationToken).ConfigureAwait(false))
            if (IsEditing(childRequest.Subagent!))
                return $"Solange {await DescribeSubagentAsync(child.RunId, cancellationToken).ConfigureAwait(false)} läuft und Dateien bearbeiten darf, wird nicht der ganze Projektordner "
                    + "zurückgesetzt. Nenne mit path genau eine Datei oder hole zuerst sein Ergebnis mit subagent.wait ab.";
        return null;
    }

    private static bool IsEditing(SubagentRunContext relation) =>
        relation.Specialization is null && SubagentAccess.Effective(relation.Access) == SubagentAccess.Edit;

    private async Task<string> DescribeSubagentAsync(string runId, CancellationToken cancellationToken)
    {
        var relation = (await _repository.GetRequestAsync(runId, cancellationToken).ConfigureAwait(false))?.Subagent;
        var task = relation?.AssignedTask.ReplaceLineEndings(" ").Trim() ?? "";
        return $"Subagent {relation?.AgentId} (runId {runId}, Auftrag: {(task.Length > 120 ? task[..120] + "…" : task)})";
    }
}
