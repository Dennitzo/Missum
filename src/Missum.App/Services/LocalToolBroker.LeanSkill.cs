using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Ai.Contracts;

namespace Missum.App.Services;

public sealed partial class LocalToolBroker
{
    /// <summary>
    /// Skill „Lean-Beweis“: after a successful write of a .lean file Missum runs lean_ehrlichkeit.py on it, after a
    /// write of Publikation.md the comparison of the cited theorem names (rule P1). The findings are added to the
    /// tool result under leanEhrlichkeit; a missing runner leaves the result unchanged.
    /// </summary>
    private async Task<JsonElement> AddLeanSkillChecksAsync(ToolProposal proposal, Guid sessionId, string workspaceRoot,
        JsonElement codingResult, CancellationToken cancellationToken)
    {
        if (researchSandbox is null || proposal.Name is not (ClientToolNames.CodingWrite or ClientToolNames.CodingEdit)
            || !proposal.Arguments.TryGetProperty("path", out var pathElement) || pathElement.GetString() is not { Length: > 0 } path)
            return codingResult;
        var lean = path.EndsWith(".lean", StringComparison.OrdinalIgnoreCase);
        var publication = string.Equals(Path.GetFileName(path), "Publikation.md", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(path.Replace('/', Path.DirectorySeparatorChar)) is null or "";
        if (!lean && !publication) return codingResult;
        try
        {
            var runner = new LeanSkillRunner(researchSandbox);
            var projectId = "research-" + sessionId.ToString("N");
            var findings = lean
                ? await runner.CheckFileAsync(projectId, workspaceRoot, path, cancellationToken).ConfigureAwait(false)
                : await runner.CheckPublicationAsync(projectId, workspaceRoot, cancellationToken).ConfigureAwait(false);
            if (findings is null) return codingResult;
            var enriched = JsonNode.Parse(codingResult.GetRawText())!.AsObject();
            enriched[lean ? "leanEhrlichkeit" : "publikationsabgleich"] = findings;
            return JsonSerializer.SerializeToElement(enriched, JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException
                                          or JsonException or System.ComponentModel.Win32Exception && !cancellationToken.IsCancellationRequested)
        {
            // The write itself succeeded; the check is reported as unavailable, the check over path runs it again.
            var enriched = JsonNode.Parse(codingResult.GetRawText())!.AsObject();
            enriched["leanEhrlichkeit"] = new JsonObject { ["verfuegbar"] = false, ["grund"] = exception.Message };
            return JsonSerializer.SerializeToElement(enriched, JsonOptions);
        }
    }
}
