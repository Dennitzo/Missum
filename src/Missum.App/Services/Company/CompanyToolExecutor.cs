using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Missum.Ai.Contracts;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>
/// Executes the company.* tools against the company record. The model only declares intent; Missum sets IDs,
/// actor, time and evidence, resolves references, enforces limits (open self-initiated initiatives, objection
/// periods, firm root) and answers every rejected call with the precise reason.
/// </summary>
public sealed partial class CompanyToolExecutor(CompanyService companies)
{
    private static readonly JsonSerializerOptions JsonOptions = MissumAiProtocol.CreateJsonOptions();
    public static readonly TimeSpan ObjectionPeriod = TimeSpan.FromHours(48);
    public const double LargeInitiativeHours = 20;

    public async Task<ClientToolResult> ExecuteAsync(CompanySessionContext context, ToolProposal proposal, string? model, string? workspace, CancellationToken cancellationToken,
        Guid? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(proposal);
        // Every model write names role, run and session, so the journal shows which conversation decided it.
        var actor = CompanyActor.ModelRole(context.Role, proposal.RunId, sessionId?.ToString("D"), model);
        var args = JsonNode.Parse(proposal.Arguments.GetRawText()) as JsonObject ?? [];
        var origin = new EvidenceOrigin(workspace, companies.DataDirectory, sessionId, proposal.RunId);
        try
        {
            JsonObject result = proposal.Name switch
            {
                CompanyToolNames.Find => await FindAsync(context, args, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Show => await ShowAsync(context, args, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Decide => await DecideAsync(context, args, actor, proposal.ProposalId, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Initiative => await InitiativeAsync(context, args, actor, proposal.ProposalId, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Task => await TaskAsync(context, args, actor, proposal.ProposalId, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Learn => await LearnAsync(context, args, actor, proposal.ProposalId, origin, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Ask => await AskAsync(context, args, actor, proposal.ProposalId, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.PublishRequest => await PublishRequestAsync(context, args, actor, proposal.ProposalId, origin, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Layout => await LayoutAsync(context, args, actor, proposal.ProposalId, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.Projects => await ProjectsAsync(context, args, actor, proposal.ProposalId, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.SiteBuild => await CompanySitePipeline.BuildAsync(context, workspace, cancellationToken).ConfigureAwait(false),
                CompanyToolNames.SiteCheck => await CompanySitePipeline.CheckAsync(context, workspace, cancellationToken).ConfigureAwait(false),
                _ => throw new CompanyValidationException($"Unbekanntes Firmenwerkzeug {proposal.Name}."),
            };
            companies.NotifyChanged(context.Ledger.CompanyId);
            var failed = result["erfolgreich"] is JsonValue ok && ok.TryGetValue<bool>(out var success) && !success;
            return new ClientToolResult(proposal.ProposalId, failed ? "failed" : "completed", JsonSerializer.SerializeToElement(result, JsonOptions),
                failed ? "company.check_failed" : null, failed ? result["meldung"]?.GetValue<string>() : null);
        }
        catch (CompanyValidationException exception)
        {
            return new ClientToolResult(proposal.ProposalId, "failed",
                JsonSerializer.SerializeToElement(new { failed = true, error = exception.Message }, JsonOptions), "company.invalid", exception.Message);
        }
    }

    // ── Reading ─────────────────────────────────────────────────────────

    private static async Task<JsonObject> FindAsync(CompanySessionContext context, JsonObject args, CancellationToken cancellationToken)
    {
        var kind = Text(args, "art");
        var text = Text(args, "text") ?? string.Empty;
        var status = Text(args, "status");
        var limit = (int)Math.Clamp(Number(args, "limit") ?? 10, 1, 20);
        List<CompanyObject> found;
        if (text.Length == 0 && kind is not null)
            found = (await context.Ledger.ListAsync(kind, status: status, cancellationToken: cancellationToken).ConfigureAwait(false)).TakeLast(limit).Reverse().ToList();
        else
            found = (await context.Ledger.SearchAsync(text, kind, limit * 2, cancellationToken).ConfigureAwait(false))
                .Where(item => status is null || item.Status == status).Take(limit).ToList();
        return new JsonObject
        {
            ["treffer"] = new JsonArray([.. found.Select(static item => (JsonNode)Brief(item))]),
            ["hinweis"] = found.Count == 0 ? "Nichts gefunden. Prüfe Schreibweise oder lege das Objekt neu an." : null,
        };
    }

    private static async Task<JsonObject> ShowAsync(CompanySessionContext context, JsonObject args, CancellationToken cancellationToken)
    {
        var id = Require(args, "id");
        var item = await context.Ledger.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new CompanyValidationException($"Objekt {id} gibt es nicht. Nutze company.find.");
        var result = new JsonObject
        {
            ["objekt"] = SqliteCompanyLedger.Row(item),
            ["art"] = item.Kind,
            ["archiviert"] = item.Archived,
            ["beziehungen"] = new JsonArray([.. (await context.Ledger.LinksAsync(id, cancellationToken).ConfigureAwait(false))
                .Select(static link => (JsonNode)new JsonObject { ["von"] = link.FromId, ["beziehung"] = link.Relation, ["zu"] = link.ToId })]),
            ["verlauf"] = new JsonArray([.. (await context.Ledger.JournalAsync(0, 8, id, newestFirst: true, cancellationToken).ConfigureAwait(false))
                .Select(static entry => (JsonNode)new JsonObject
                {
                    ["nr"] = entry.Seq, ["zeit"] = entry.At.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), ["akteur"] = entry.ActorClass.ToString(),
                    ["rolle"] = entry.ActorRole, ["operation"] = entry.Operation, ["begruendung"] = entry.Rationale,
                })]),
        };
        if (args["herkunft"] is JsonValue trace && trace.TryGetValue<bool>(out var wanted) && wanted)
        {
            result["herkunft"] = new JsonArray([.. (await context.Ledger.TraceAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false))
                .Select(static step => (JsonNode)new JsonObject { ["ebene"] = step.Depth, ["beziehung"] = step.Relation, ["objekt"] = Brief(step.Value) })]);
        }
        return result;
    }

    // ── Decisions and initiatives ──────────────────────────────────────

    private static async Task<JsonObject> DecideAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, CancellationToken cancellationToken)
    {
        var data = Pick(args, "kontext", "optionen", "wahl", "begruendung", "prognose_p", "prognose_kriterium", "wiedervorlage");
        var links = new List<CompanyLinkTarget>();
        CompanyObject? basisObject = null;
        if (Text(args, "bezug") is { } basis)
        {
            basisObject = await RequireObjectAsync(context.Ledger, basis, null, cancellationToken).ConfigureAwait(false);
            links.Add(new CompanyLinkTarget("basiert_auf", basis));
        }
        var findingStatus = Text(args, "befund_status");
        if (findingStatus is not null)
        {
            // The management handles findings itself (the owner no longer acknowledges them in the inbox).
            if (findingStatus is not ("behoben" or "akzeptiert")) throw new CompanyValidationException("befund_status ist behoben oder akzeptiert.");
            if (!context.IsManagement) throw new CompanyValidationException("Befunde schließt die Geschäftsführung.");
            if (basisObject is not { Kind: CompanyKinds.Befund }) throw new CompanyValidationException("befund_status braucht bezug=<INT-ID> eines Befunds.");
            if (basisObject.Status != "offen") throw new CompanyValidationException($"{basisObject.Id} ist bereits {basisObject.Status}.");
        }
        if (Text(args, "ersetzt") is { } previous) _ = await RequireObjectAsync(context.Ledger, previous, CompanyKinds.Entscheidung, cancellationToken).ConfigureAwait(false);
        var created = await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Entscheidung, Require(args, "titel"), data,
            Links: links, Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
        if (findingStatus is not null)
        {
            // Findings are written by Missum; the decision carries the management's reasoning.
            await context.Ledger.UpdateAsync(new CompanyUpdateRequest(basisObject!.Id, Status: findingStatus,
                Rationale: $"Von der Geschäftsführung mit {created.Value.Id} {(findingStatus == "behoben" ? "als behoben" : "als akzeptiert")} geschlossen",
                IdempotencyKey: key + ":befund"), CompanyActor.Host("Geschäftsführung", actor.RunId), cancellationToken).ConfigureAwait(false);
        }
        if (Text(args, "ersetzt") is { } replaced)
        {
            await context.Ledger.UpdateAsync(new CompanyUpdateRequest(replaced, Status: "ersetzt", Rationale: "Ersetzt durch " + created.Value.Id,
                AddLinks: [new CompanyLinkTarget("ersetzt", created.Value.Id)], IdempotencyKey: key + ":ersetzt"), actor, cancellationToken).ConfigureAwait(false);
        }
        return Saved(created.Value, "Entscheidung festgehalten.");
    }

    private static async Task<JsonObject> InitiativeAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, CancellationToken cancellationToken)
    {
        var action = Require(args, "aktion");
        var data = Pick(args, "ziel", "wert", "erfolgskriterium", "pruefer", "abbruchkriterium", "budget_stunden", "bereich", "sparte");
        var ledger = context.Ledger;
        if (action == "anlegen")
        {
            var basis = Text(args, "bezug");
            var basisObject = basis is null ? null : await RequireObjectAsync(ledger, basis, null, cancellationToken).ConfigureAwait(false);
            // Only an open directive of the owner makes an initiative commissioned; everything else is the model's own.
            var selfInitiated = basisObject is not { Kind: CompanyKinds.Weisung, Status: "offen" or "in_arbeit" };
            data["eigeninitiiert"] = selfInitiated;
            var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
            if (selfInitiated)
            {
                var limit = (int)(firm?.Number("max_eigene_vorhaben") ?? 2);
                var open = (await ledger.ListAsync(CompanyKinds.Vorhaben, cancellationToken: cancellationToken).ConfigureAwait(false))
                    .Count(static item => item.Flag("eigeninitiiert") && item.Status is "aktiv" or "einspruchsfrist" or "pausiert");
                if (open >= limit)
                    throw new CompanyValidationException($"Es sind bereits {open} selbst initiierte Vorhaben offen (Grenze {limit}). Schließe oder breche erst eines ab, bevor du ein neues beginnst.");
            }
            var large = (Number(args, "budget_stunden") ?? 0) > LargeInitiativeHours && selfInitiated;
            var links = basis is null ? new List<CompanyLinkTarget>() : [new CompanyLinkTarget("setzt_um", basis)];
            var created = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Vorhaben, Require(args, "titel"), data,
                Status: large ? "einspruchsfrist" : null, Links: links, Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
            if (large)
            {
                await ledger.UpdateAsync(new CompanyUpdateRequest(created.Value.Id, Data: new JsonObject
                {
                    ["frist_ende"] = DateTimeOffset.UtcNow.Add(ObjectionPeriod).ToString("O", CultureInfo.InvariantCulture),
                }, Rationale: "Großes selbst initiiertes Vorhaben: Einspruchsfrist 48 Stunden", IdempotencyKey: key + ":frist"), CompanyActor.Host(), cancellationToken).ConfigureAwait(false);
                return Saved(created.Value, "Vorhaben angelegt; es startet nach 48 Stunden ohne Einspruch des Inhabers.");
            }
            return Saved(created.Value, "Vorhaben angelegt.");
        }
        var id = Require(args, "id");
        var current = await RequireObjectAsync(ledger, id, CompanyKinds.Vorhaben, cancellationToken).ConfigureAwait(false);
        var status = action switch
        {
            "pausieren" => "pausiert",
            "fortsetzen" => "aktiv",
            "abbrechen" => "abgebrochen",
            "erreicht" => "erreicht",
            _ => null,
        };
        if (current.Status == "einspruchsfrist" && status is "aktiv" or "erreicht" or "pausiert")
            throw new CompanyValidationException($"{id} ist in der Einspruchsfrist. Es startet erst, wenn die Frist ohne Einspruch abläuft.");
        // Criteria are fixed in advance: changing them afterwards would let any result count as success.
        foreach (var field in new[] { "erfolgskriterium", "pruefer", "abbruchkriterium" })
        {
            if (data[field] is JsonValue value && value.ToString() != current.Text(field))
                throw new CompanyValidationException($"{field} ist vorab festgelegt und bleibt. Eine Änderung schlägst du dem Inhaber mit company.ask vor.");
        }
        if (current.Flag("eigeninitiiert") && Number(args, "budget_stunden") is { } hours && hours > LargeInitiativeHours && (current.Number("budget_stunden") ?? 0) <= LargeInitiativeHours)
            throw new CompanyValidationException($"Mehr als {LargeInitiativeHours} Stunden machen {id} zu einem großen Vorhaben. Lege dafür ein neues Vorhaben an; es durchläuft die Einspruchsfrist.");
        if (status == "erreicht")
        {
            if (current.Text("pruefer") == "inhaber")
            {
                var request = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, "Erreicht? " + current.Title, new JsonObject
                {
                    ["art"] = "zustimmung",
                    ["gegenstand"] = $"Die Geschäftsführung hält das Vorhaben {current.Id} für erreicht. Erfolgskriterium: {current.Text("erfolgskriterium")}",
                    ["empfehlung"] = Text(args, "begruendung"),
                }, Links: [new CompanyLinkTarget("betrifft", current.Id)], IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
                return Saved(request.Value, "Das Erfolgskriterium prüft der Inhaber; die Anfrage liegt in seinem Posteingang.");
            }
            var tasks = await ledger.QueryAsync(CompanyQuery.Parse(new JsonObject
            {
                ["quelle"] = "aufgabe", ["filter"] = new JsonArray(new JsonObject { ["feld"] = "vorhaben", ["op"] = "ist", ["wert"] = id }), ["gruppe"] = "status", ["mass"] = "anzahl",
            }), cancellationToken).ConfigureAwait(false);
            var unfinished = tasks.Rows.Where(static row => row["gruppe"]!.GetValue<string>() is "offen" or "laeuft" or "blockiert").Sum(static row => row["wert"]!.GetValue<double>());
            var finished = tasks.Rows.Where(static row => row["gruppe"]!.GetValue<string>() == "erledigt").Sum(static row => row["wert"]!.GetValue<double>());
            if (unfinished > 0 || finished == 0)
                throw new CompanyValidationException($"Missum bestätigt {id} erst, wenn alle Aufgaben erledigt sind und mindestens eine erledigt wurde (offen: {unfinished}, erledigt: {finished}).");
        }
        var updated = await ledger.UpdateAsync(new CompanyUpdateRequest(id, Title: Text(args, "titel"), Data: data.Count == 0 ? null : data, Status: status,
            Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
        return Saved(updated.Value, "Vorhaben aktualisiert.");
    }

    // ── Tasks ───────────────────────────────────────────────────────────

    private static async Task<JsonObject> TaskAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, CancellationToken cancellationToken)
    {
        var action = Require(args, "aktion");
        var ledger = context.Ledger;
        var data = Pick(args, "beschreibung", "vorhaben", "weisung", "entscheidung", "rolle", "bereich", "fortsetzung_von", "rang", "akzeptanz", "ergebnis", "offene_punkte", "selbsteinschaetzung");
        if (action == "anlegen")
        {
            // Every task runs in an approved project; Meetings projects are only read, never prompted.
            var areaId = Text(args, "bereich") ?? throw new CompanyValidationException("bereich fehlt: Nenne das freigegebene Projekt (BER-ID aus company.projects), in dem die Aufgabe läuft.");
            var area = await RequireObjectAsync(ledger, areaId, CompanyKinds.Bereich, cancellationToken).ConfigureAwait(false);
            if (area.Archived) throw new CompanyValidationException($"{areaId} ist nicht mehr für die Firma freigegeben.");
            if (CompanyProjects.IsReadOnlyMode(area.Text("modus") ?? string.Empty))
                throw new CompanyValidationException($"{areaId} ist ein Meetings-Projekt und nur lesbar. Lies seine Dateien (Notizen, Chat, Transkript) mit coding.read.");
            if (Text(args, "fortsetzung_von") is { } previousId
                && await RequireObjectAsync(ledger, previousId, CompanyKinds.Aufgabe, cancellationToken).ConfigureAwait(false) is { } previous && previous.Text("bereich") != areaId)
                throw new CompanyValidationException($"{previousId} lief in einem anderen Projekt; fortgesetzt wird nur eine Firmensitzung desselben Projekts.");
            if (Text(args, "vorhaben") is { } initiativeId && await RequireObjectAsync(ledger, initiativeId, CompanyKinds.Vorhaben, cancellationToken).ConfigureAwait(false) is { Status: not "aktiv" } initiative)
                throw new CompanyValidationException($"{initiativeId} ist {initiative.Status}; Aufgaben gibt es nur für aktive Vorhaben.");
            if (Text(args, "weisung") is { } directiveId && await RequireObjectAsync(ledger, directiveId, CompanyKinds.Weisung, cancellationToken).ConfigureAwait(false) is { Status: not ("offen" or "in_arbeit") } closed)
                throw new CompanyValidationException($"{directiveId} ist {closed.Status}.");
            if (Text(args, "entscheidung") is { } decisionId) _ = await RequireObjectAsync(ledger, decisionId, CompanyKinds.Entscheidung, cancellationToken).ConfigureAwait(false);
            if (!data.ContainsKey("rang")) data["rang"] = Text(args, "weisung") is not null ? 1 : 5;
            if (!data.ContainsKey("beschreibung")) data["beschreibung"] = Require(args, "titel");
            var created = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aufgabe, Require(args, "titel"), data,
                Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
            var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
            if ((firm?.Number("autonomiestufe") ?? 1) < 1)
            {
                // Autonomy level 0: every change needs the owner's yes, so every task waits for release.
                await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, "Freigeben: " + Shorten(created.Value.Title, 100), new JsonObject
                {
                    ["art"] = "zustimmung",
                    ["gegenstand"] = $"Die Geschäftsführung möchte die Aufgabe {created.Value.Id} ausführen lassen: {Shorten(data["beschreibung"]!.GetValue<string>(), 1200)}",
                }, Links: [new CompanyLinkTarget("betrifft", created.Value.Id)], IdempotencyKey: key + ":freigabe"), actor, cancellationToken).ConfigureAwait(false);
            }
            if (Text(args, "weisung") is { } directive && await ledger.GetAsync(directive, cancellationToken).ConfigureAwait(false) is { Status: "offen" })
                await ledger.UpdateAsync(new CompanyUpdateRequest(directive, Status: "in_arbeit", Rationale: "Aufgabe " + created.Value.Id + " angelegt", IdempotencyKey: key + ":weisung"),
                    CompanyActor.Host(), cancellationToken).ConfigureAwait(false);
            return Saved(created.Value, "Aufgabe angelegt. Missum startet sie in der Rangfolge im passenden Bereich.");
        }
        var id = Text(args, "id") ?? context.TaskId ?? throw new CompanyValidationException("id der Aufgabe fehlt.");
        var current = await RequireObjectAsync(ledger, id, CompanyKinds.Aufgabe, cancellationToken).ConfigureAwait(false);
        if (action == "starten")
            throw new CompanyValidationException("Aufgaben startet Missum selbst in der Rangfolge; ein Lauf kann sie nicht starten.");
        // Only the run of the task itself reports it done; the planning session and other runs cannot close tasks.
        if (action == "erledigt" && (context.IsManagement || context.TaskId != id))
            throw new CompanyValidationException(context.IsManagement
                ? "Die Geschäftsführung schließt keine Aufgaben ab; das tut der Lauf der Aufgabe mit seinem Ergebnis."
                : context.TaskId is null ? "Diese Projektsitzung hat keine eigene Aufgabe; ein Auftrag des Inhabers hier braucht keinen Abschluss mit company.task."
                : $"Dieser Lauf bearbeitet {context.TaskId}; andere Aufgaben schließt er nicht ab.");
        if (!context.IsManagement && id != context.TaskId)
            throw new CompanyValidationException(context.TaskId is null
                ? "Diese Projektsitzung hat keine eigene Aufgabe; Aufgaben ändert die Geschäftsführung."
                : $"Dieser Lauf bearbeitet {context.TaskId}; andere Aufgaben ändert die Geschäftsführung.");
        var status = action switch
        {
            "starten" => "laeuft",
            "erledigt" => "erledigt",
            "blockiert" => "blockiert",
            "abbrechen" => "abgebrochen",
            _ => null,
        };
        if (status == "erledigt" && current.Status == "offen")
            throw new CompanyValidationException($"Aufgabe {id} läuft noch nicht. Missum startet sie selbst; abschließen kann sie nur ihr Lauf.");
        if (status == "erledigt" && !data.ContainsKey("ergebnis"))
            throw new CompanyValidationException("Beim Abschluss gehört ein ergebnis dazu (was wurde erreicht, mit welchen Belegen).");
        var updated = await ledger.UpdateAsync(new CompanyUpdateRequest(id, Title: Text(args, "titel"), Data: data.Count == 0 ? null : data, Status: status,
            Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
        return Saved(updated.Value, status == "erledigt" ? "Aufgabe abgeschlossen. Missum committet die Änderungen und prüft die Belege." : "Aufgabe aktualisiert.");
    }

    // ── Knowledge ──────────────────────────────────────────────────────

    private static async Task<JsonObject> LearnAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, EvidenceOrigin origin, CancellationToken cancellationToken)
    {
        var statement = Require(args, "aussage");
        var ledger = context.Ledger;
        var sameAs = Text(args, "gleich_wie");
        var replaces = Text(args, "ersetzt");
        if (sameAs is not null) _ = await RequireObjectAsync(ledger, sameAs, CompanyKinds.Erkenntnis, cancellationToken).ConfigureAwait(false);
        if (replaces is not null) _ = await RequireObjectAsync(ledger, replaces, CompanyKinds.Erkenntnis, cancellationToken).ConfigureAwait(false);
        if (sameAs is null && replaces is null && await FindDuplicateAsync(ledger, statement, cancellationToken).ConfigureAwait(false) is { } duplicate)
            throw new CompanyValidationException($"Diese Erkenntnis gibt es vermutlich schon: {duplicate.Id} „{duplicate.Title}“. Gib gleich_wie={duplicate.Id} oder ersetzt={duplicate.Id} an, oder formuliere den Unterschied.");
        var data = Pick(args, "aussage", "unterart", "konfidenz", "erfindung_status");
        if (sameAs is not null) data["gleich_wie"] = sameAs;
        if (replaces is not null) data["ersetzt_objekt"] = replaces;
        if (args["belege"] is JsonArray evidence)
            data["belege"] = new JsonArray([.. (await ResolveEvidenceAsync(context, evidence, origin, cancellationToken).ConfigureAwait(false)).Select(static item => (JsonNode)JsonValue.Create(item))]);
        if (Text(args, "unterart") == "erfindung" && !data.ContainsKey("erfindung_status")) data["erfindung_status"] = "gemeldet";
        var title = Text(args, "titel") ?? Shorten(statement, 90);
        var links = Text(args, "bezug") is { } basis ? new List<CompanyLinkTarget> { new("basiert_auf", basis) } : [];
        var created = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Erkenntnis, title, data, Links: links, IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
        if (replaces is not null)
            await ledger.UpdateAsync(new CompanyUpdateRequest(replaces, Status: "ersetzt", Rationale: "Ersetzt durch " + created.Value.Id, IdempotencyKey: key + ":ersetzt"), actor, cancellationToken).ConfigureAwait(false);
        return Saved(created.Value, "Erkenntnis festgehalten.");
    }

    private static async Task<CompanyObject?> FindDuplicateAsync(SqliteCompanyLedger ledger, string statement, CancellationToken cancellationToken)
    {
        var candidates = await ledger.SearchAsync(statement, CompanyKinds.Erkenntnis, 5, cancellationToken).ConfigureAwait(false);
        var words = Words(statement);
        if (words.Count == 0) return null;
        foreach (var candidate in candidates.Where(static item => item.Status == "aktiv"))
        {
            var other = Words(candidate.Text("aussage") ?? candidate.Title);
            if (other.Count == 0) continue;
            var overlap = words.Intersect(other).Count() / (double)Math.Max(words.Count, other.Count);
            if (overlap >= 0.8) return candidate;
        }
        return null;
    }

    /// <summary>Where a tool call came from: the working folder for relative paths and the run whose „ev-…“ tool evidence it may cite.</summary>
    private sealed record EvidenceOrigin(string? Workspace, string? DataDirectory, Guid? SessionId, string? RunId);

    [GeneratedRegex("^ev-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolEvidencePattern();

    /// <summary>File paths in a registered area and tool evidence „ev-…“ become content-addressed evidence; IDs stay as they are.</summary>
    private static async Task<List<string>> ResolveEvidenceAsync(CompanySessionContext context, JsonArray evidence, EvidenceOrigin origin, CancellationToken cancellationToken)
    {
        var resolved = new List<string>();
        foreach (var item in evidence.Select(static node => node?.GetValue<string>()?.Trim()).Where(static item => !string.IsNullOrEmpty(item)))
        {
            if (CompanyKinds.FromId(item) is not null)
            {
                // Evidence is something observed: sources, stored files, tool steps, experiments, publications – not model text.
                var found = await context.Ledger.GetAsync(item!, cancellationToken).ConfigureAwait(false)
                    ?? throw new CompanyValidationException($"Beleg {item} gibt es nicht.");
                if (!EvidenceKinds.Contains(found.Kind, StringComparer.Ordinal))
                    throw new CompanyValidationException($"{item} ({found.Kind}) ist kein Beleg. Belege sind Quellen, Dateien, Werkzeugschritte, Läufe, Experimente oder Publikationen.");
                resolved.Add(item!);
                continue;
            }
            resolved.Add(await StoreEvidenceAsync(context, item!, origin, cancellationToken).ConfigureAwait(false));
        }
        return resolved;
    }

    /// <summary>
    /// Turns a cited file or tool evidence into a Beleg (BEL) with a content-addressed copy. Tool evidence „ev-…“ is
    /// the stored input and output of a tool step of this session (what the model saw); a file must lie in an area.
    /// </summary>
    private static async Task<string> StoreEvidenceAsync(CompanySessionContext context, string item, EvidenceOrigin origin, CancellationToken cancellationToken)
    {
        if (ToolEvidencePattern().IsMatch(item))
        {
            var text = await ReadToolEvidenceAsync(item, origin, cancellationToken).ConfigureAwait(false)
                ?? throw new CompanyValidationException($"Den Werkzeugbeleg {item} gibt es in dieser Sitzung nicht. Zitiere eine Beleg-ID aus einem Werkzeugergebnis dieser Sitzung, eine Datei im Projekt oder eine Akte-ID (BEL, QUE, SCH …).");
            var toolStored = await context.Ledger.StoreEvidenceAsync(System.Text.Encoding.UTF8.GetBytes(text), "werkzeug", item, cancellationToken).ConfigureAwait(false);
            var toolRecord = await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Beleg, "Werkzeugbeleg " + item, new JsonObject
            {
                ["art"] = "werkzeug", ["hash"] = toolStored.Hash, ["pfad"] = Path.GetRelativePath(context.Ledger.DirectoryPath, toolStored.StoredPath),
                ["herkunft"] = $"{item} (Sitzung {origin.SessionId:D})",
            }, IdempotencyKey: "beleg:" + toolStored.Hash), CompanyActor.Host(), cancellationToken).ConfigureAwait(false);
            return toolRecord.Value.Id;
        }
        var path = Path.IsPathFullyQualified(item) ? item : origin.Workspace is null ? null : Path.GetFullPath(Path.Combine(origin.Workspace, item));
        if (path is null || !File.Exists(path) || CompanyPolicy.Denied(path)
            || !context.Areas.Any(area => CompanyPolicy.IsUnder(path, area.Path)) && !CompanyPolicy.IsUnder(path, origin.Workspace))
            throw new CompanyValidationException($"Beleg „{Shorten(item, 80)}“ ist weder eine Akte-ID noch ein Werkzeugbeleg (ev-…) noch eine Datei in einem Projekt der Firma.");
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var stored = await context.Ledger.StoreEvidenceAsync(bytes, "datei", path, cancellationToken).ConfigureAwait(false);
        var record = await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Beleg, Path.GetFileName(path), new JsonObject
        {
            ["art"] = "datei", ["hash"] = stored.Hash, ["pfad"] = Path.GetRelativePath(context.Ledger.DirectoryPath, stored.StoredPath), ["herkunft"] = path,
        }, IdempotencyKey: "beleg:" + stored.Hash), CompanyActor.Host(), cancellationToken).ConfigureAwait(false);
        return record.Value.Id;
    }

    /// <summary>Reads all channels of a tool evidence of this session (the store checks that it belongs to the session).</summary>
    private static async Task<string?> ReadToolEvidenceAsync(string evidenceId, EvidenceOrigin origin, CancellationToken cancellationToken)
    {
        if (origin.DataDirectory is null || origin.SessionId is not { } session || session == Guid.Empty || string.IsNullOrWhiteSpace(origin.RunId)) return null;
        Missum.Core.Coding.CodingRunEvidenceStore store;
        try { store = new Missum.Core.Coding.CodingRunEvidenceStore(origin.DataDirectory, session, origin.RunId); }
        catch (ArgumentException) { return null; }
        var text = new System.Text.StringBuilder();
        foreach (var stream in new[] { "input", "stdout", "stderr", "result" })
        {
            var offset = 0;
            try
            {
                while (true)
                {
                    var page = await store.ReadOutputAsync(evidenceId, stream, offset, 32000, cancellationToken).ConfigureAwait(false);
                    if (offset == 0 && page.Text.Length > 0) text.Append("## ").Append(stream).Append('\n');
                    text.Append(page.Text);
                    if (!page.HasMore || page.NextOffset <= offset || text.Length > 4_000_000) break;
                    offset = page.NextOffset;
                }
                if (text.Length > 0 && text[^1] != '\n') text.Append('\n');
            }
            catch (FileNotFoundException) { return null; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return null; }
        }
        return text.Length == 0 ? null : text.ToString();
    }

    // ── Owner requests ─────────────────────────────────────────────────

    private static async Task<JsonObject> AskAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, CancellationToken cancellationToken)
    {
        var art = Require(args, "art");
        var data = Pick(args, "art", "gegenstand", "optionen", "empfehlung", "vorschlag_art");
        if (Text(args, "vorschlag_daten") is { } raw)
        {
            try
            {
                var proposed = JsonNode.Parse(raw) as JsonObject ?? throw new CompanyValidationException("vorschlag_daten muss ein JSON-Objekt sein.");
                if (Text(args, "vorschlag_titel") is { } proposedTitle) proposed["titel"] = proposedTitle;
                data["vorschlag_daten"] = proposed;
            }
            catch (JsonException exception)
            {
                throw new CompanyValidationException("vorschlag_daten ist kein gültiges JSON: " + exception.Message);
            }
        }
        else if (Text(args, "vorschlag_titel") is { } proposedTitle) data["vorschlag_daten"] = new JsonObject { ["titel"] = proposedTitle };
        if (art == "vorschlag" && Text(args, "vorschlag_art") is null)
            throw new CompanyValidationException("Ein Vorschlag braucht vorschlag_art (sparte, rolle, ziel, richtlinie, projekt, vorhaben, autonomie).");
        if (art == "vorschlag" && Text(args, "vorschlag_art") is { } proposalKind)
        {
            // Validate the proposed object now, so an accepted proposal can be written without surprises.
            var check = data["vorschlag_daten"] as JsonObject ?? throw new CompanyValidationException("Ein Vorschlag braucht vorschlag_daten mit den Feldern des Objekts.");
            var kind = proposalKind switch
            {
                "sparte" => CompanyKinds.Sparte, "rolle" => CompanyKinds.Rolle, "ziel" => CompanyKinds.Ziel, "richtlinie" => CompanyKinds.Richtlinie,
                "vorhaben" => CompanyKinds.Vorhaben, _ => null,
            };
            if (proposalKind == "projekt")
            {
                var projectMode = check["modus"]?.GetValue<string>() ?? string.Empty;
                if (!CompanyKinds.ProjectModes.Contains(projectMode, StringComparer.Ordinal) || CompanyProjects.IsReadOnlyMode(projectMode))
                    throw new CompanyValidationException("Ein Projektvorschlag braucht vorschlag_daten mit modus (chatgpt, codex oder science), titel und zweck.");
            }
            else if (kind is not null)
            {
                // The model often writes beschreibung where the kind calls it zweck (and the other way round).
                var spec = CompanyKinds.Require(kind);
                // The name of the proposed object is its title (vorschlag_titel); the model often writes it as „name“.
                foreach (var alias in new[] { "name", "bezeichnung" })
                {
                    if (check[alias] is JsonValue named && named.TryGetValue<string>(out var nameText) && spec.Field(alias) is null)
                    {
                        check.Remove(alias);
                        if (check["titel"] is null && !string.IsNullOrWhiteSpace(nameText)) check["titel"] = nameText.Trim();
                    }
                }
                foreach (var (given, wanted) in new[] { ("beschreibung", "zweck"), ("zweck", "beschreibung") })
                {
                    if (check[given] is { } value && spec.Field(given) is null && spec.Field(wanted) is not null && check[wanted] is null)
                    {
                        check.Remove(given);
                        check[wanted] = value;
                    }
                }
                var probe = (JsonObject)check.DeepClone();
                var probeTitle = probe["titel"]?.GetValue<string>() ?? Text(args, "titel") ?? "Vorschlag";
                probe.Remove("titel");
                CompanyValidation.ValidateCreate(new CompanyCreateRequest(kind, probeTitle, probe), CompanyActor.Host(), id => context.Ledger.GetAsync(id, cancellationToken).GetAwaiter().GetResult());
            }
            else if (!CompanyValidation.TryGetNumber(check["autonomiestufe"], out var level) || level is < 0 or > 2)
            {
                throw new CompanyValidationException("Ein Autonomie-Vorschlag braucht vorschlag_daten {\"autonomiestufe\": 0, 1 oder 2}.");
            }
        }
        var title = Text(args, "titel") ?? Shorten(Require(args, "gegenstand"), 90);
        var created = await context.Ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, title, data, IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
        var objection = art == "vorschlag" && Text(args, "vorschlag_art") is { } objectionKind && CompanyService.ObjectionKinds.Contains(objectionKind, StringComparer.Ordinal);
        if (objection)
        {
            await context.Ledger.UpdateAsync(new CompanyUpdateRequest(created.Value.Id, Data: new JsonObject
            {
                ["frist"] = DateTimeOffset.UtcNow.Add(ObjectionPeriod).ToString("O", CultureInfo.InvariantCulture),
            }, Rationale: "Einspruchsverfahren: gilt nach 48 Stunden ohne Widerspruch", IdempotencyKey: key + ":frist"), CompanyActor.Host(), cancellationToken).ConfigureAwait(false);
            return Saved(created.Value, "Vorschlag eingereicht. Er gilt nach 48 Stunden ohne Einspruch des Inhabers.");
        }
        return Saved(created.Value, "Anfrage liegt im Posteingang des Inhabers.");
    }

    // ── Publication ────────────────────────────────────────────────────

    [GeneratedRegex(@"^(?<text>.*?)\s*\[(?<ids>[^\[\]]+)\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ClaimPattern();

    private static async Task<JsonObject> PublishRequestAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, EvidenceOrigin origin, CancellationToken cancellationToken)
    {
        var ledger = context.Ledger;
        var claims = (args["aussagen"] as JsonArray ?? []).Select(static node => node?.GetValue<string>()?.Trim()).Where(static item => !string.IsNullOrEmpty(item)).ToList();
        var parsed = new List<(string Text, string[] Evidence)>();
        foreach (var claim in claims)
        {
            var match = ClaimPattern().Match(claim!);
            if (!match.Success)
                throw new CompanyValidationException($"Aussage ohne Belege in eckigen Klammern: „{Shorten(claim!, 80)}“. Belege angeben oder die Aussage aus dem Inhalt entfernen.");
            var ids = match.Groups["ids"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var position = 0; position < ids.Length; position++)
            {
                // A cited project file or tool evidence (ev-…) becomes a Beleg first, like in company.learn.
                if (CompanyKinds.FromId(ids[position]) is null)
                    ids[position] = await StoreEvidenceAsync(context, ids[position], origin, cancellationToken).ConfigureAwait(false);
                var id = ids[position];
                var evidence = await ledger.GetAsync(id, cancellationToken).ConfigureAwait(false);
                if (evidence is null) throw new CompanyValidationException($"Beleg {id} der Aussage „{Shorten(match.Groups["text"].Value, 60)}“ gibt es nicht.");
                if (evidence.Kind == CompanyKinds.Inhalt && evidence.Text("realitaet") == "fiktion_altbestand")
                    throw new CompanyValidationException($"{id} ist fiktiver Altbestand und kein Beleg.");
                if (!EvidenceKinds.Contains(evidence.Kind, StringComparer.Ordinal) && !(evidence.Kind == CompanyKinds.Erkenntnis && evidence.Text("unterart") == "fakt"))
                    throw new CompanyValidationException($"{id} ({evidence.Kind}) ist kein Beleg. Belege sind Quellen, Dateien, Werkzeugschritte, Läufe, Experimente, Publikationen oder belegte Fakten.");
            }
            parsed.Add((match.Groups["text"].Value, ids));
        }
        var data = Pick(args, "art", "slug", "realitaet", "sparte", "ersatz_fuer", "fundstelle");
        if (Text(args, "art") is { } art && !ContentKindPattern().IsMatch(art))
            throw new CompanyValidationException("art ist der Ordnername unter content/ (a–z, 0–9, _ und -).");
        var revise = args["ueberarbeiten"] is JsonValue reviseValue && reviseValue.TryGetValue<bool>(out var reviseFlag) && reviseFlag;
        CompanyObject content;
        if (Text(args, "inhalt") is { } existingId)
        {
            var existing = await RequireObjectAsync(ledger, existingId, CompanyKinds.Inhalt, cancellationToken).ConfigureAwait(false);
            if (revise)
            {
                // Opening published content takes it offline until the new version is approved again.
                var opened = await CompanySitePipeline.OpenForRevisionAsync(ledger, existing, actor, cancellationToken).ConfigureAwait(false);
                return Saved(opened, "Zur Überarbeitung geöffnet und bis zur erneuten Freigabe offline. Ändere den Inhalt, dann company.publish_request ohne ueberarbeiten.");
            }
            if (existing.Status is "veroeffentlicht" or "zurueckgenommen")
                throw new CompanyValidationException($"{existingId} ist {existing.Status}. Erst mit ueberarbeiten=true öffnen, dann ändern und neu einreichen.");
            content = (await ledger.UpdateAsync(new CompanyUpdateRequest(existingId, Title: Text(args, "titel"), Data: data, Status: existing.Status == "geprueft" ? "entwurf" : null,
                Rationale: Text(args, "begruendung") ?? "Neue Fassung eingereicht", IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false)).Value;
        }
        else
        {
            content = (await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Inhalt, Require(args, "titel"), data,
                Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false)).Value;
        }
        var claimIds = new JsonArray();
        var index = 0;
        foreach (var (text, evidence) in parsed)
        {
            var claim = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aussage, Shorten(text, 180), new JsonObject
            {
                ["wortlaut"] = text, ["belege"] = new JsonArray([.. evidence.Select(static item => (JsonNode)JsonValue.Create(item))]), ["inhalt"] = content.Id,
            }, Links: [new CompanyLinkTarget("verwendet_in", content.Id)], IdempotencyKey: key + ":aussage:" + index.ToString(CultureInfo.InvariantCulture)),
                actor, cancellationToken).ConfigureAwait(false);
            claimIds.Add(claim.Value.Id);
            index++;
        }
        await CompanySitePipeline.EnqueuePublicationAsync(context, content.Id, cancellationToken).ConfigureAwait(false);
        var result = Saved(content, "Eingereicht. Missum prüft Webseite, Aussagen und Belege in frischem Kontext und veröffentlicht danach lokal.");
        result["aussagen"] = claimIds;
        return result;
    }

    // ── Projects ───────────────────────────────────────────────────────

    /// <summary>
    /// liste: the approved projects per mode with rights, commits, the company's own sessions (from its tasks) and
    /// open tasks – never the owner's sessions. anlegen: a new project in the owner's project folder; directly at
    /// autonomy level 2, otherwise as a request to the owner.
    /// </summary>
    private static async Task<JsonObject> ProjectsAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, CancellationToken cancellationToken)
    {
        var ledger = context.Ledger;
        var action = Text(args, "aktion") ?? "liste";
        if (action == "liste")
        {
            var tasks = await ledger.ListAsync(CompanyKinds.Aufgabe, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            var projects = new JsonArray();
            foreach (var project in await CompanyProjects.BoundAsync(ledger, cancellationToken).ConfigureAwait(false))
            {
                var own = tasks.Where(task => task.Text("bereich") == project.Id).ToList();
                projects.Add(new JsonObject
                {
                    ["id"] = project.Id, ["name"] = project.Title, ["modus"] = project.Text("modus"), ["pfad"] = project.Text("pfad"),
                    ["rechte"] = project.Text("rechte"), ["commits"] = project.Flag("commit"),
                    ["nur_lesen"] = CompanyProjects.IsReadOnlyMode(project.Text("modus") ?? string.Empty) || project.Text("rechte") == "lesen",
                    ["offene_aufgaben"] = new JsonArray([.. own.Where(static task => task.Status is "offen" or "laeuft" or "blockiert").Take(10)
                        .Select(static task => (JsonNode)new JsonObject { ["id"] = task.Id, ["status"] = task.Status, ["titel"] = task.Title })]),
                    ["firmensitzungen"] = new JsonArray([.. own.Where(static task => task.Text("sitzung") is not null).TakeLast(8)
                        .Select(static task => (JsonNode)new JsonObject { ["aufgabe"] = task.Id, ["titel"] = task.Title, ["status"] = task.Status })]),
                });
            }
            var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
            return new JsonObject
            {
                ["projekte"] = projects,
                ["neue_projekte_in"] = CompanyDirectory.ReadDescriptor(ledger.DirectoryPath)?.Headquarters is { } home ? home + "\\<Modus>\\<Projektname>" : null,
                ["hinweis"] = "Alle Aufgaben eines Projekts laufen nacheinander in dessen einer Firmensitzung „Firma · Projekt“ (company.task bereich=<ID>; fortsetzung_von=<AUF-ID> verknüpft mit einer früheren Aufgabe). Sitzungen des Inhabers sind nicht einsehbar; lies die Projektdateien mit coding.read.",
            };
        }
        if (action != "anlegen") throw new CompanyValidationException("aktion muss liste oder anlegen sein.");
        if (!context.IsManagement) throw new CompanyValidationException("Neue Projekte legt nur die Geschäftsführung an; melde den Bedarf im Ergebnis der Aufgabe.");
        var mode = Require(args, "modus");
        if (!CompanyKinds.ProjectModes.Contains(mode, StringComparer.Ordinal) || CompanyProjects.IsReadOnlyMode(mode))
            throw new CompanyValidationException("modus muss chatgpt, codex oder science sein; Meetings-Projekte legt nur der Inhaber an.");
        var name = Require(args, "name");
        var purpose = Text(args, "zweck") ?? throw new CompanyValidationException("zweck fehlt: Wofür braucht die Firma das Projekt?");
        var level = (int)((await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false))?.Number("autonomiestufe") ?? 1);
        if (level >= 2)
        {
            var created = await CompanyProjects.CreateAsync(ledger, mode, name, purpose, actor, Text(args, "begruendung") ?? "Neues Projekt der Firma (Autonomiestufe 2)", cancellationToken).ConfigureAwait(false);
            await CompanySitePipeline.RecordFindingAsync(ledger, created.Id, "neues-projekt",
                $"Die Geschäftsführung hat das Projekt „{created.Title}“ ({CompanyProjects.ModeTitle(mode)}) in {created.Text("pfad")} angelegt.", cancellationToken).ConfigureAwait(false);
            return Saved(created, "Projekt angelegt und freigegeben (volle Rechte, ohne Commits). Die erste Aufgabe legt dort eine Firmensitzung an.");
        }
        var request = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, "Neues Projekt: " + name, new JsonObject
        {
            ["art"] = "vorschlag", ["vorschlag_art"] = "projekt",
            ["gegenstand"] = $"Die Geschäftsführung möchte ein neues {CompanyProjects.ModeTitle(mode)}-Projekt „{name}“ anlegen: {purpose}",
            ["vorschlag_daten"] = new JsonObject { ["titel"] = name, ["modus"] = mode, ["zweck"] = purpose },
            ["empfehlung"] = Text(args, "begruendung"),
        }, IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
        return Saved(request.Value, "Die Autonomiestufe erlaubt kein eigenes Projekt; die Anfrage liegt im Posteingang des Inhabers.");
    }

    // ── Layout ─────────────────────────────────────────────────────────

    private static async Task<JsonObject> LayoutAsync(CompanySessionContext context, JsonObject args, CompanyActor actor, string key, CancellationToken cancellationToken)
    {
        var action = Require(args, "aktion");
        var target = Require(args, "ziel");
        var ledger = context.Ledger;
        var kind = target switch
        {
            "ansicht" => CompanyKinds.Ansicht,
            "modul" => CompanyKinds.Modul,
            "kennzahl" => CompanyKinds.Kennzahl,
            "bereich" => throw new CompanyValidationException("Projekte gibt der Inhaber in den Einstellungen frei; neue legst du mit company.projects an."),
            _ => throw new CompanyValidationException("ziel muss ansicht, modul oder kennzahl sein."),
        };
        var data = kind switch
        {
            CompanyKinds.Ansicht => Pick(args, "symbol", "zweck", "position"),
            CompanyKinds.Modul => Pick(args, "ansicht", "typ", "spalten", "position", "zweck", "inhalt", "objekt", "kennzahl"),
            _ => Pick(args, "einheit", "zielwert", "richtung", "zweck"),
        };
        if (data.Remove("position", out var position) && position is not null)
        {
            data[kind is CompanyKinds.Modul ? "position" : "reihenfolge"] = position;
        }
        // Modules have a datenquelle, metrics an abfrage: the model mixes them up, so both names work for both.
        var queryField = kind == CompanyKinds.Kennzahl ? "abfrage" : "datenquelle";
        foreach (var json in new[] { "datenquelle", "darstellung", "abfrage" })
        {
            if (Text(args, json) is not { } raw) continue;
            var field = json == "darstellung" ? json : queryField;
            if (kind is not (CompanyKinds.Modul or CompanyKinds.Kennzahl) && json != "darstellung") continue;
            try
            {
                data[field] = JsonNode.Parse(raw) as JsonObject ?? throw new CompanyValidationException(json + " muss ein JSON-Objekt sein.");
            }
            catch (JsonException exception)
            {
                throw new CompanyValidationException(json + " ist kein gültiges JSON: " + exception.Message);
            }
        }
        if (kind == CompanyKinds.Modul && action == "anlegen" && Text(args, "ansicht") is { } view)
        {
            var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
            var limit = (int)(firm?.Number("max_module_je_ansicht") ?? 12);
            var count = (await ledger.ListAsync(CompanyKinds.Modul, cancellationToken: cancellationToken).ConfigureAwait(false)).Count(item => item.Text("ansicht") == view);
            if (count >= limit) throw new CompanyValidationException($"Die Ansicht {view} hat bereits {count} Module (Grenze {limit}). Archiviere zuerst eines.");
        }
        if (kind == CompanyKinds.Modul && action == "anlegen" && await IsHiddenDuplicateAsync(ledger, Text(args, "titel"), cancellationToken).ConfigureAwait(false))
            throw new CompanyValidationException("Ein gleichnamiges Modul hat der Inhaber ausgeblendet; es wird nicht erneut angelegt.");
        switch (action)
        {
            case "anlegen":
                var created = await ledger.CreateAsync(new CompanyCreateRequest(kind, Require(args, "titel"), data, Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
                return Saved(created.Value, "Angelegt.");
            case "aendern":
            case "verschieben":
                _ = await RequireObjectAsync(ledger, Require(args, "id"), kind, cancellationToken).ConfigureAwait(false);
                var updated = await ledger.UpdateAsync(new CompanyUpdateRequest(Require(args, "id"), Title: Text(args, "titel"), Data: data, Rationale: Text(args, "begruendung"), IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
                return Saved(updated.Value, "Geändert.");
            case "archivieren":
                _ = await RequireObjectAsync(ledger, Require(args, "id"), kind, cancellationToken).ConfigureAwait(false);
                var archived = await ledger.UpdateAsync(new CompanyUpdateRequest(Require(args, "id"), Archive: true, Rationale: Text(args, "begruendung") ?? "Nicht mehr benötigt", IdempotencyKey: key), actor, cancellationToken).ConfigureAwait(false);
                return Saved(archived.Value, "Archiviert.");
            default:
                throw new CompanyValidationException("aktion muss anlegen, aendern, verschieben oder archivieren sein.");
        }
    }

    private static async Task<bool> IsHiddenDuplicateAsync(SqliteCompanyLedger ledger, string? title, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var modules = await ledger.ListAsync(CompanyKinds.Modul, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        return modules.Any(item => item.Flag("inhaber_ausgeblendet") && string.Equals(item.Title, title.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    // ── Helpers ────────────────────────────────────────────────────────

    /// <summary>Kinds that count as evidence: observed by Missum or the outside world, not written by the model.</summary>
    private static readonly string[] EvidenceKinds =
        [CompanyKinds.Beleg, CompanyKinds.Quelle, CompanyKinds.Schritt, CompanyKinds.Lauf, CompanyKinds.Experiment, CompanyKinds.Publikation];

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex ContentKindPattern();

    /// <summary>Loads an object and checks its kind (null = any kind), so no tool works on the wrong kind of object.</summary>
    private static async Task<CompanyObject> RequireObjectAsync(SqliteCompanyLedger ledger, string id, string? kind, CancellationToken cancellationToken)
    {
        var item = await ledger.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw new CompanyValidationException($"{id} gibt es nicht.");
        if (kind is not null && item.Kind != kind)
            throw new CompanyValidationException($"{id} ist {CompanyKinds.Require(item.Kind).Title}, erwartet wird {CompanyKinds.Require(kind).Title}.");
        return item;
    }

    internal static JsonObject Brief(CompanyObject item)
    {
        var summary = item.Text("aussage") ?? item.Text("beschreibung") ?? item.Text("ziel") ?? item.Text("zweck") ?? item.Text("gegenstand") ?? item.Text("text") ?? item.Text("wortlaut");
        return new JsonObject
        {
            ["id"] = item.Id, ["art"] = item.Kind, ["status"] = item.Status, ["titel"] = item.Title,
            ["kurz"] = summary is null ? null : Shorten(summary, 200),
        };
    }

    private static JsonObject Saved(CompanyObject item, string message) => new()
    {
        ["erfolgreich"] = true, ["id"] = item.Id, ["art"] = item.Kind, ["status"] = item.Status, ["titel"] = item.Title, ["meldung"] = message,
    };

    private static JsonObject Pick(JsonObject args, params string[] names)
    {
        var data = new JsonObject();
        foreach (var name in names)
        {
            if (args.TryGetPropertyValue(name, out var value) && value is not null) data[name] = value.DeepClone();
        }
        return data;
    }

    private static string? Text(JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static double? Number(JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var node) && CompanyValidation.TryGetNumber(node, out var number) ? number : null;

    private static string Require(JsonObject args, string name) =>
        Text(args, name) ?? throw new CompanyValidationException($"{name} fehlt.");

    internal static string Shorten(string text, int maximum)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= maximum ? single : single[..(maximum - 1)].TrimEnd() + "…";
    }

    private static HashSet<string> Words(string text) =>
        text.ToLowerInvariant().Split([' ', ',', '.', ';', ':', '!', '?', '(', ')', '„', '“', '"', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(static word => word.Length > 3).ToHashSet(StringComparer.Ordinal);
}
