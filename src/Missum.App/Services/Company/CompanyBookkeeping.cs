using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Missum.Ai.Contracts;
using Missum.Core.Company;

namespace Missum.App.Services.Company;

/// <summary>
/// „Missum bucht“: every tool step of a company session becomes a host-written object in the company record,
/// linked to its run and task. Mutations and fetched web sources are stored content-addressed as evidence, so
/// the provenance chain does not depend on session caches. Bookkeeping never blocks or fails the agent run.
/// </summary>
public sealed class CompanyBookkeeping(ILogger<CompanyBookkeeping> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = MissumAiProtocol.CreateJsonOptions();
    /// <summary>Runs of this process that are still open (gateway run id → LAU id). Static: one bookkeeping per process.</summary>
    private static readonly ConcurrentDictionary<string, string> OpenRuns = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs left „läuft“ by a previous process (closed app, crash) end as „abgebrochen“; the end event never came.
    /// Runs of this process are left alone.
    /// </summary>
    public static async Task CloseStaleRunsAsync(ICompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var live = OpenRuns.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var run in await ledger.ListAsync(CompanyKinds.Lauf, status: "laeuft", cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (live.Contains(run.Id)) continue;
            await ledger.UpdateAsync(new CompanyUpdateRequest(run.Id, Status: "abgebrochen", Rationale: "Missum wurde beendet, bevor der Lauf abgeschlossen war"),
                CompanyActor.Host("Buchhaltung"), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string?> EnsureRunAsync(CompanySessionContext context, string gatewayRunId, Guid sessionId, string? model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (OpenRuns.TryGetValue(gatewayRunId, out var known)) return known;
        try
        {
            var created = await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Lauf, (context.IsManagement ? "Planung " : "Aufgabe ") + (context.TaskId ?? sessionId.ToString("N")[..8]), new JsonObject
            {
                ["gateway_lauf"] = gatewayRunId, ["sitzung"] = sessionId.ToString("D"), ["aufgabe"] = context.TaskId, ["rolle"] = context.Role,
                ["modell"] = model, ["modus"] = context.IsManagement ? "management" : context.Area?.Mode,
            }, IdempotencyKey: "lauf:" + gatewayRunId), CompanyActor.Host("Buchhaltung", gatewayRunId, sessionId.ToString("D")), cancellationToken).ConfigureAwait(false);
            OpenRuns[gatewayRunId] = created.Value.Id;
            return created.Value.Id;
        }
        catch (Exception exception) when (exception is CompanyValidationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            CompanyLog.Failed(logger, "Lauf buchen " + gatewayRunId, exception);
            return null;
        }
    }

    public async Task FinishRunAsync(CompanySessionContext context, string gatewayRunId, string status, string? summary, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OpenRuns.TryRemove(gatewayRunId, out var id)) return;
        try
        {
            await context.Ledger.UpdateAsync(new CompanyUpdateRequest(id, Status: status, Data: summary is null ? null : new JsonObject { ["ergebnis"] = CompanyToolExecutor.Shorten(summary, 1900) },
                IdempotencyKey: "lauf-ende:" + gatewayRunId), CompanyActor.Host("Buchhaltung", gatewayRunId), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is CompanyValidationException or Microsoft.Data.Sqlite.SqliteException)
        {
            CompanyLog.Failed(logger, "Laufende buchen " + gatewayRunId, exception);
        }
    }

    /// <summary>Books one client tool step (file tools, commands, company tools are booked by their own objects).</summary>
    public async Task RecordClientStepAsync(CompanySessionContext context, string gatewayRunId, ToolProposal proposal, ClientToolResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(result);
        if (proposal.Name is CompanyToolNames.Find or CompanyToolNames.Show) return;
        var status = result.Status switch { "completed" => "erfolgreich", "rejected" => "abgelehnt", "failed" => "fehlgeschlagen", _ => "unbekannt" };
        var arguments = proposal.Arguments.GetRawText();
        var resultJson = JsonSerializer.Serialize(result, JsonOptions);
        string? evidence = null;
        try
        {
            if (proposal.RiskClass != ToolRiskClass.ReadOnly || status == "abgelehnt")
            {
                var stored = await context.Ledger.StoreEvidenceAsync(System.Text.Encoding.UTF8.GetBytes(
                    "{\"werkzeug\":" + JsonSerializer.Serialize(proposal.Name) + ",\"argumente\":" + arguments + ",\"ergebnis\":" + resultJson + "}"),
                    "werkzeug", proposal.Name, cancellationToken).ConfigureAwait(false);
                evidence = stored.Hash;
            }
            var files = Files(proposal);
            var data = new JsonObject
            {
                ["lauf"] = gatewayRunId, ["werkzeug"] = proposal.Name, ["argumente_hash"] = CompanyHashing.Sha256(arguments),
                ["ergebnis_hash"] = CompanyHashing.Sha256(resultJson), ["risiko"] = proposal.RiskClass.ToString(),
                ["kurz"] = CompanyToolExecutor.Shorten(StepSummary(proposal) + (result.Message is { Length: > 0 } message ? " · " + message : string.Empty), 590),
                ["aufgabe"] = context.TaskId, ["beleg"] = evidence,
            };
            if (files.Count > 0) data["dateien"] = new JsonArray([.. files.Select(static item => (JsonNode)JsonValue.Create(item))]);
            await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Schritt, CompanyToolExecutor.Shorten(proposal.Name + " · " + StepSummary(proposal), 190), data,
                Status: status, IdempotencyKey: "schritt:" + proposal.ProposalId), CompanyActor.Host("Buchhaltung", gatewayRunId), cancellationToken).ConfigureAwait(false);
            // One finding per task and tool, not one per attempt; the step itself keeps the exact reason.
            // A permission request in the owner's inbox replaces the finding.
            if (status == "abgelehnt" && result.ErrorCode != "company.permission")
                await CompanySitePipeline.RecordFindingAsync(context.Ledger, context.TaskId, "richtlinie",
                    $"Ein Firmenlauf{(context.TaskId is null ? string.Empty : " für " + context.TaskId)} versuchte {proposal.Name} entgegen den Richtlinien (Details im Werkzeugschritt).", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is CompanyValidationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            CompanyLog.Failed(logger, "Werkzeugschritt buchen " + proposal.Name, exception);
        }
    }

    /// <summary>Books a gateway-executed tool (web.search, web.fetch …). Fetched pages become sources with a snapshot.</summary>
    public async Task RecordServerStepAsync(CompanySessionContext context, string gatewayRunId, string operationId, string toolName, JsonElement arguments, JsonElement result, bool succeeded, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            var raw = result.GetRawText();
            var stored = await context.Ledger.StoreEvidenceAsync(System.Text.Encoding.UTF8.GetBytes(raw), "werkzeug", toolName, cancellationToken).ConfigureAwait(false);
            await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Schritt, CompanyToolExecutor.Shorten(toolName + " · " + Describe(arguments), 190), new JsonObject
            {
                ["lauf"] = gatewayRunId, ["werkzeug"] = toolName, ["argumente_hash"] = CompanyHashing.Sha256(arguments.GetRawText()), ["ergebnis_hash"] = stored.Hash,
                ["risiko"] = "ReadOnly", ["kurz"] = CompanyToolExecutor.Shorten(Describe(arguments), 590), ["aufgabe"] = context.TaskId, ["beleg"] = stored.Hash,
            }, Status: succeeded ? "erfolgreich" : "fehlgeschlagen", IdempotencyKey: "server:" + operationId), CompanyActor.Host("Buchhaltung", gatewayRunId), cancellationToken).ConfigureAwait(false);
            if (succeeded && toolName == "web.fetch" && arguments.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            {
                var canonical = url.GetString()!.Trim();
                await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Quelle, CompanyToolExecutor.Shorten(canonical, 190), new JsonObject
                {
                    ["url"] = canonical, ["abgerufen"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["hash"] = stored.Hash,
                    ["snapshot"] = Path.GetRelativePath(context.Ledger.DirectoryPath, stored.StoredPath), ["extern"] = true,
                }, IdempotencyKey: "quelle:" + canonical + ":" + stored.Hash), CompanyActor.Host("Buchhaltung", gatewayRunId), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is CompanyValidationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            CompanyLog.Failed(logger, "Serverschritt buchen " + toolName, exception);
        }
    }

    /// <summary>
    /// The gateway's summary of a company tool call is generic („Missum soll company.task lokal ausführen“); the
    /// journal reads better with what was asked: action, target and title or ID.
    /// </summary>
    private static string StepSummary(ToolProposal proposal)
    {
        if (!(proposal.Name.StartsWith("company.", StringComparison.Ordinal) || proposal.Name.StartsWith("site.", StringComparison.Ordinal))
            || proposal.Arguments.ValueKind != JsonValueKind.Object)
            return proposal.Summary;
        var parts = new List<string>();
        foreach (var name in new[] { "aktion", "ziel", "art", "vorschlag_art", "id", "titel", "abfrage", "begriff", "aussage", "gegenstand", "inhalt" })
        {
            if (proposal.Arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                parts.Add(name is "titel" or "aussage" or "gegenstand" ? "„" + CompanyToolExecutor.Shorten(text, 120) + "“" : CompanyToolExecutor.Shorten(text, 60));
            if (parts.Count >= 4) break;
        }
        return parts.Count == 0 ? proposal.Summary : string.Join(" ", parts);
    }

    private static string Describe(JsonElement arguments)
    {
        foreach (var name in new[] { "query", "url", "task", "queries" })
        {
            if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value))
                return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }
        return arguments.GetRawText();
    }

    private static List<string> Files(ToolProposal proposal)
    {
        var files = new List<string>();
        if (proposal.Arguments.ValueKind == JsonValueKind.Object && proposal.Arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
            files.Add(path.GetString()!);
        return files;
    }
}
