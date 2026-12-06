using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>
/// The website is the company's centre and its only channel. Content lives in content/&lt;art&gt;/&lt;slug&gt;/ with
/// meta.json (status entwurf | veroeffentlicht | zurueckgenommen); the deterministic generator renders only
/// published content. Publishing means: checks green, claims counter-checked in a fresh context, hash bound,
/// meta.json set to veroeffentlicht by the host, site rebuilt and committed locally. Nothing is pushed.
/// </summary>
public sealed class CompanySitePipeline(CompanyModelClient model, ILogger<CompanySitePipeline> logger)
{
    private const string QueueKey = "_veroeffentlichung_warteschlange";
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly SemaphoreSlim QueueGate = new(1, 1);

    /// <summary>The content folder of a kind is the kind itself: content/&lt;art&gt;/&lt;slug&gt;, as the website's content model defines it.</summary>
    public static string FolderFor(string art) => CompanyDirectory.Slug(art).Replace('-', '_') is { Length: > 0 } folder ? folder : "sonstiges";

    public static async Task<string?> WebsiteAsync(ICompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        return firm?.Text("webseite");
    }

    public static async Task<JsonObject> BuildAsync(CompanySessionContext context, string? workspace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var site = await RequireGeneratorAsync(context.Ledger, workspace, cancellationToken).ConfigureAwait(false);
        var result = await CompanyProcess.RunAsync("node", ["tools/build-site.mjs"], site, BuildTimeout, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["erfolgreich"] = result.Succeeded,
            ["meldung"] = result.Succeeded ? "Webseite neu erzeugt. Jetzt site.check aufrufen." : "Der Generator meldet Fehler.",
            ["ausgabe"] = Tail(result.Output, 6000),
            ["fehler"] = Tail(result.Error, 4000),
        };
    }

    public static async Task<JsonObject> CheckAsync(CompanySessionContext context, string? workspace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var site = await RequireGeneratorAsync(context.Ledger, workspace, cancellationToken).ConfigureAwait(false);
        var report = await CheckFolderAsync(site, cancellationToken).ConfigureAwait(false);
        await RememberCheckAsync(context.Ledger, report, cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>Keeps the figures of the newest site check (contents, fictional legacy) for the briefing.</summary>
    public static async Task RememberCheckAsync(ICompanyLedger ledger, JsonObject report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(report);
        var summary = new JsonObject
        {
            ["zeit"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            ["erfolgreich"] = report["erfolgreich"]?.DeepClone(),
            ["fehler"] = report["fehler"] is JsonArray errors ? errors.Count : 0,
            ["inhalte"] = report["inhalte"]?.DeepClone(),
            ["fiktion"] = report["fiktion"]?.DeepClone(),
        };
        await ledger.WriteMetaAsync("_webseitenpruefung", summary.ToJsonString(), CompanyActor.Host("Prüfung"), cancellationToken).ConfigureAwait(false);
    }

    public static async Task<JsonObject> CheckFolderAsync(string site, CancellationToken cancellationToken)
    {
        var result = await CompanyProcess.RunAsync("node", ["tools/check-site.mjs", "--json"], site, BuildTimeout, cancellationToken).ConfigureAwait(false);
        var report = CompanyModelClient.ExtractJson(result.Output);
        var json = report is { } value ? JsonNode.Parse(value.GetRawText()) as JsonObject ?? [] : [];
        json["erfolgreich"] = result.Succeeded && report is not null;
        json["meldung"] = result.Succeeded ? "Prüfung sauber." : "Die Prüfung meldet Fehler; behebe jede genannte Stelle und prüfe erneut.";
        if (report is null) json["ausgabe"] = Tail(result.Output + result.Error, 6000);
        return json;
    }

    private static async Task<string> RequireGeneratorAsync(ICompanyLedger ledger, string? workspace, CancellationToken cancellationToken)
    {
        var site = await WebsiteAsync(ledger, cancellationToken).ConfigureAwait(false)
            ?? throw new CompanyValidationException("Die Firma hat keine Webseite registriert.");
        if (workspace is not null && !CompanyPolicy.IsUnder(workspace, site))
            throw new CompanyValidationException("site.build und site.check laufen nur in Aufgaben des Webseiten-Bereichs.");
        if (!File.Exists(Path.Combine(site, "tools", "build-site.mjs")))
            throw new CompanyValidationException("Die Webseite hat noch keinen Generator (tools/build-site.mjs).");
        return site;
    }

    // ── Publication queue ──────────────────────────────────────────────

    public static Task EnqueuePublicationAsync(CompanySessionContext context, string contentId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EnqueuePublicationAsync(context.Ledger, contentId, cancellationToken);
    }

    public static async Task EnqueuePublicationAsync(ICompanyLedger ledger, string contentId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        await QueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queue = await QueueAsync(ledger, cancellationToken).ConfigureAwait(false);
            if (!queue.Contains(contentId, StringComparer.Ordinal)) queue.Add(contentId);
            await ledger.WriteMetaAsync(QueueKey, JsonSerializer.Serialize(queue), CompanyActor.Host("Veröffentlichung"), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            QueueGate.Release();
        }
    }

    private static async Task DequeueAsync(SqliteCompanyLedger ledger, string contentId, CancellationToken cancellationToken)
    {
        await QueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queue = await QueueAsync(ledger, cancellationToken).ConfigureAwait(false);
            if (queue.Remove(contentId))
                await ledger.WriteMetaAsync(QueueKey, JsonSerializer.Serialize(queue), CompanyActor.Host("Veröffentlichung"), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            QueueGate.Release();
        }
    }

    public static async Task<List<string>> QueueAsync(ICompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var raw = await ledger.ReadMetaAsync(QueueKey, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(raw) ? [] : JsonSerializer.Deserialize<List<string>>(raw) ?? [];
    }

    /// <summary>
    /// Processes the next queued publication. Returns a short German report, or null when nothing was done (empty
    /// queue, weekly limit reached – the items wait for the next week). The item leaves the queue before the long
    /// work starts, so owner approvals queued meanwhile are kept; one broken item never blocks the company.
    /// </summary>
    public async Task<string?> ProcessNextAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var queue = await QueueAsync(ledger, cancellationToken).ConfigureAwait(false);
        if (queue.Count == 0) return null;
        var contentId = queue[0];
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        var weekly = (int)(firm?.Number("veroeffentlichungen_je_woche") ?? 20);
        var lastWeek = await ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"journal","filter":[{"feld":"operation","op":"ist","wert":"status:veroeffentlicht"},{"feld":"zeit","op":"letzte_tage","wert":7}],"mass":"anzahl"}"""), cancellationToken).ConfigureAwait(false);
        if (lastWeek.Value >= weekly)
        {
            var week = ISOWeek.GetYear(DateTime.Now).ToString(CultureInfo.InvariantCulture) + "-" + ISOWeek.GetWeekOfYear(DateTime.Now).ToString("00", CultureInfo.InvariantCulture);
            if (await ledger.ReadMetaAsync("_wochengrenze", cancellationToken).ConfigureAwait(false) != week)
            {
                await ledger.WriteMetaAsync("_wochengrenze", week, CompanyActor.Host("Veröffentlichung"), cancellationToken).ConfigureAwait(false);
                await RecordFindingAsync(ledger, null, "wochengrenze", $"Die Wochengrenze von {weekly} Veröffentlichungen ist erreicht; {queue.Count} Inhalt(e) warten auf die nächste Woche.", cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        await DequeueAsync(ledger, contentId, cancellationToken).ConfigureAwait(false);
        try
        {
            return await PublishAsync(ledger, contentId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await EnqueuePublicationAsync(ledger, contentId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CompanyLog.Failed(logger, "Veröffentlichung " + contentId, exception);
            await RecordFindingAsync(ledger, contentId, "veroeffentlichung", exception.Message, cancellationToken).ConfigureAwait(false);
            return $"{contentId}: {exception.Message}";
        }
    }

    /// <summary>
    /// Opens published (or withdrawn) content for revision: meta.json goes back to „entwurf“, the site is rebuilt
    /// without it and committed. Until the new version is approved, the content is offline.
    /// </summary>
    public static async Task<CompanyObject> OpenForRevisionAsync(SqliteCompanyLedger ledger, CompanyObject content, CompanyActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(content);
        if (content.Status is "entwurf") return content;
        var site = await RequireGeneratorAsync(ledger, null, cancellationToken).ConfigureAwait(false);
        var metaPath = Path.Combine(ContentFolder(site, content), "meta.json");
        if (File.Exists(metaPath) && JsonNode.Parse(await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false)) is JsonObject meta)
        {
            meta["status"] = "entwurf";
            await WriteJsonAsync(metaPath, meta, cancellationToken).ConfigureAwait(false);
            var build = await CompanyProcess.RunAsync("node", ["tools/build-site.mjs"], site, BuildTimeout, cancellationToken).ConfigureAwait(false);
            if (!build.Succeeded) throw new InvalidOperationException("Der Generator schlug beim Öffnen zur Überarbeitung fehl: " + Tail(build.Error + build.Output, 400));
            await CommitAsync(site, $"Zur Überarbeitung geöffnet: {content.Title}", [("Missum-Inhalt", content.Id)], cancellationToken).ConfigureAwait(false);
        }
        return (await ledger.UpdateAsync(new CompanyUpdateRequest(content.Id, Status: "entwurf", Rationale: "Zur Überarbeitung geöffnet; offline bis zur erneuten Freigabe"),
            actor, cancellationToken).ConfigureAwait(false)).Value;
    }

    private async Task<string> PublishAsync(SqliteCompanyLedger ledger, string contentId, CancellationToken cancellationToken)
    {
        var host = CompanyActor.Host("Veröffentlichung");
        var content = await ledger.GetAsync(contentId, cancellationToken).ConfigureAwait(false)
            ?? throw new CompanyValidationException($"Inhalt {contentId} gibt es nicht.");
        if (content.Text("realitaet") == "fiktion_altbestand") throw new CompanyValidationException("Fiktiver Altbestand wird nicht veröffentlicht.");
        if (content.Kind != CompanyKinds.Inhalt) throw new CompanyValidationException($"{contentId} ist kein Inhalt.");
        if (content.Status is "veroeffentlicht" or "archiviert") return $"{contentId} ist bereits {content.Status}.";
        var site = await RequireGeneratorAsync(ledger, null, cancellationToken).ConfigureAwait(false);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);

        var folder = ContentFolder(site, content);
        if (!Directory.Exists(folder)) throw new CompanyValidationException($"Der Inhaltsordner {Path.GetRelativePath(site, folder)} fehlt.");

        // 1. Counter-check every claim in a fresh context, only against evidence excerpts.
        // Archived claims count too: archiving a disputed claim must not skip its check.
        var claims = (await ledger.ListAsync(CompanyKinds.Aussage, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(item => item.Text("inhalt") == contentId && item.Status is "ungeprueft" or "strittig" or "widerlegt").ToList();
        var blocked = new List<string>();
        var blockedIds = new List<string>();
        foreach (var claim in claims)
        {
            if (claim.Status == "widerlegt") { blocked.Add($"{claim.Id} (widerlegt)"); blockedIds.Add(claim.Id + " (widerlegt)"); continue; }
            var verdict = await ReviewClaimAsync(ledger, claim, cancellationToken).ConfigureAwait(false);
            var status = verdict.Verdict switch { "ja" => "gestuetzt", "nein" => "widerlegt", _ => "strittig" };
            await ledger.UpdateAsync(new CompanyUpdateRequest(claim.Id, Status: status, Data: new JsonObject { ["pruefung"] = Shorten(verdict.Reason, 1100) },
                Rationale: "Gegenprüfung in frischem Kontext"), CompanyActor.Host("Prüfung"), cancellationToken).ConfigureAwait(false);
            if (status != "gestuetzt") { blocked.Add($"{claim.Id} ({status}): {Shorten(verdict.Reason, 160)}"); blockedIds.Add($"{claim.Id} ({status})"); }
        }
        if (blocked.Count > 0)
        {
            // The finding keeps the verdicts; the repair task only names the claims, so it stays editable within its
            // length limit – each claim carries its full verdict in „pruefung“.
            await CreateRepairAsync(ledger, content, "Gegenprüfung nicht bestanden: " + string.Join("; ", blocked), cancellationToken,
                $"Gegenprüfung nicht bestanden für {blockedIds.Count} Aussage(n): {string.Join(", ", blockedIds)}. Das Urteil steht je Aussage im Feld „pruefung“ (company.show).").ConfigureAwait(false);
            return $"{contentId} bleibt Entwurf: {blocked.Count} Aussage(n) nicht belegt.";
        }

        // 2. Below autonomy level 2 the owner approves first. An approval is bound to the reviewed content hash and
        //    used once; a changed content or a used approval leads to a new request, a rejected hash stays rejected.
        var reviewedHash = await HashFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        string? approvalId = null;
        if ((firm?.Number("autonomiestufe") ?? 1) < 2)
        {
            var approval = await ApprovalAsync(ledger, contentId, cancellationToken).ConfigureAwait(false);
            var bound = approval?.Text("gebundener_hash") == reviewedHash;
            var used = approval is not null && content.Text("freigabe") == approval.Id;
            if (approval is { Status: "angenommen" } && bound && !used)
            {
                approvalId = approval.Id;
            }
            else if (approval is { Status: "offen" } && bound)
            {
                return $"{contentId} wartet auf die Freigabe des Inhabers.";
            }
            else if (approval is { Status: "abgelehnt" } && bound)
            {
                return $"{contentId} wurde in dieser Fassung vom Inhaber abgelehnt; erst eine überarbeitete Fassung wird erneut vorgelegt.";
            }
            else
            {
                if (approval is { Status: "offen" })
                    await ledger.UpdateAsync(new CompanyUpdateRequest(approval.Id, Status: "zurueckgezogen", Rationale: "Der Inhalt wurde geändert; eine neue Freigabe folgt"), host, cancellationToken).ConfigureAwait(false);
                if (content.Status == "entwurf")
                    await ledger.UpdateAsync(new CompanyUpdateRequest(contentId, Status: "geprueft", Data: new JsonObject { ["geprueft_hash"] = reviewedHash },
                        Rationale: "Gegenprüfung bestanden; wartet auf Freigabe"), host, cancellationToken).ConfigureAwait(false);
                var request = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, "Veröffentlichen: " + content.Title, new JsonObject
                {
                    ["art"] = "veroeffentlichung",
                    ["gegenstand"] = $"{contentId} „{content.Title}“ hat die Prüfungen und die Gegenprüfung bestanden. Freigeben, um ihn auf der Webseite zu veröffentlichen.",
                }, Links: [new CompanyLinkTarget("betrifft", contentId)]), host, cancellationToken).ConfigureAwait(false);
                await ledger.UpdateAsync(new CompanyUpdateRequest(request.Value.Id, Data: new JsonObject { ["gebundener_hash"] = reviewedHash }), host, cancellationToken).ConfigureAwait(false);
                return $"{contentId} wartet auf die Freigabe des Inhabers.";
            }
        }

        // 3. Mark as published in meta.json, rebuild and check the whole site. On any failure the original bytes
        //    of meta.json come back and the site is rebuilt from them.
        var metaPath = Path.Combine(folder, "meta.json");
        var original = await File.ReadAllBytesAsync(metaPath, cancellationToken).ConfigureAwait(false);
        var meta = JsonNode.Parse(original) as JsonObject ?? throw new CompanyValidationException("meta.json ist kein JSON-Objekt.");
        meta["status"] = "veroeffentlicht";
        meta["akte"] = contentId;
        meta["autor"] = firm?.Text("autor") ?? (firm?.Title is { } firmName ? firmName + " AI" : "KI");
        if (firm?.Text("lizenz_inhalte") is { } licence) meta["lizenz"] = licence;
        var published = false;
        string? commit;
        try
        {
            await WriteJsonAsync(metaPath, meta, cancellationToken).ConfigureAwait(false);
            var build = await CompanyProcess.RunAsync("node", ["tools/build-site.mjs"], site, BuildTimeout, cancellationToken).ConfigureAwait(false);
            var check = build.Succeeded ? await CheckFolderAsync(site, cancellationToken).ConfigureAwait(false) : null;
            if (!build.Succeeded || check?["erfolgreich"]?.GetValue<bool>() != true)
            {
                var problem = !build.Succeeded ? Tail(build.Error + build.Output, 800) : Tail(check!.ToJsonString(), 800);
                await CreateRepairAsync(ledger, content, "Webseitenprüfung vor der Veröffentlichung fehlgeschlagen: " + problem, cancellationToken).ConfigureAwait(false);
                return $"{contentId} bleibt Entwurf: Generator oder Prüfung schlugen fehl.";
            }

            // 4. The published state must be exactly the reviewed (and approved) one; then commit and record.
            var hash = await HashFolderAsync(folder, cancellationToken).ConfigureAwait(false);
            if (hash != reviewedHash)
                throw new CompanyValidationException($"Der Inhalt von {contentId} hat sich während der Veröffentlichung geändert; er wird neu geprüft.");
            await ledger.UpdateAsync(new CompanyUpdateRequest(contentId, Status: content.Status == "entwurf" ? "geprueft" : null,
                Data: new JsonObject { ["hash"] = hash, ["geprueft_hash"] = hash }, Rationale: "Prüfungen grün, Gegenprüfung bestanden"), host, cancellationToken).ConfigureAwait(false);
            var chain = await ledger.VerifyChainAsync(cancellationToken).ConfigureAwait(false);
            commit = await CommitAsync(site, $"Veröffentlicht: {content.Title}", [("Missum-Inhalt", contentId), ("Missum-Journal", chain.Intact ? chain.Head : "unterbrochen")],
                cancellationToken, firm?.Text("autor")).ConfigureAwait(false);
            var data = new JsonObject { ["commit"] = commit ?? "ohne-git" };
            if (approvalId is not null) data["freigabe"] = approvalId;
            await ledger.UpdateAsync(new CompanyUpdateRequest(contentId, Status: "veroeffentlicht", Data: data,
                Rationale: approvalId is null ? "Lokal veröffentlicht (Autonomiestufe 2)" : "Lokal veröffentlicht mit Freigabe " + approvalId,
                Evidence: commit is null ? null : ["commit:" + commit]), host, cancellationToken).ConfigureAwait(false);
            published = true;
        }
        finally
        {
            if (!published)
            {
                await File.WriteAllBytesAsync(metaPath, original, CancellationToken.None).ConfigureAwait(false);
                await CompanyProcess.RunAsync("node", ["tools/build-site.mjs"], site, BuildTimeout, CancellationToken.None).ConfigureAwait(false);
            }
        }
        CompanyLog.Info(logger, contentId + " veröffentlicht");
        return $"{contentId} „{content.Title}“ veröffentlicht{(commit is null ? string.Empty : " (Commit " + commit[..Math.Min(7, commit.Length)] + ")")}.";
    }

    /// <summary>The newest publication request for a content item (linked with „betrifft“).</summary>
    private static async Task<CompanyObject?> ApprovalAsync(SqliteCompanyLedger ledger, string contentId, CancellationToken cancellationToken)
    {
        CompanyObject? newest = null;
        foreach (var link in await ledger.LinksAsync(contentId, cancellationToken).ConfigureAwait(false))
        {
            if (link.Relation != "betrifft" || link.ToId != contentId) continue;
            if (await ledger.GetAsync(link.FromId, cancellationToken).ConfigureAwait(false) is { Kind: CompanyKinds.Anfrage } request
                && request.Text("art") == "veroeffentlichung" && (newest is null || request.CreatedSeq > newest.CreatedSeq))
                newest = request;
        }
        return newest;
    }

    /// <summary>The owner's one-click rollback: the content goes back to zurueckgenommen, the site is rebuilt and committed.</summary>
    public static async Task<string> RollbackAsync(SqliteCompanyLedger ledger, string contentId, string? reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var content = await ledger.GetAsync(contentId, cancellationToken).ConfigureAwait(false) ?? throw new CompanyValidationException($"Inhalt {contentId} gibt es nicht.");
        if (content.Kind != CompanyKinds.Inhalt) throw new CompanyValidationException($"{contentId} ist kein Inhalt.");
        // A second click or a stale button does nothing (one rollback, one autonomy step).
        if (content.Status != "veroeffentlicht") throw new CompanyValidationException($"{contentId} ist {content.Status} und kann nicht zurückgenommen werden.");
        var site = await RequireGeneratorAsync(ledger, null, cancellationToken).ConfigureAwait(false);
        var folder = ContentFolder(site, content);
        var metaPath = Path.Combine(folder, "meta.json");
        if (!File.Exists(metaPath) || JsonNode.Parse(await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false)) is not JsonObject meta)
            throw new CompanyValidationException($"meta.json von {contentId} fehlt; die Webseite und die Akte passen nicht zusammen.");
        meta["status"] = "zurueckgenommen";
        await WriteJsonAsync(metaPath, meta, cancellationToken).ConfigureAwait(false);
        var build = await CompanyProcess.RunAsync("node", ["tools/build-site.mjs"], site, BuildTimeout, cancellationToken).ConfigureAwait(false);
        if (!build.Succeeded)
            throw new InvalidOperationException("Der Generator schlug bei der Rücknahme fehl; meta.json steht auf zurückgenommen, die Seiten sind noch alt: " + Tail(build.Error + build.Output, 400));
        var commit = await CommitAsync(site, $"Zurückgenommen: {content.Title}", [("Missum-Inhalt", contentId)], cancellationToken).ConfigureAwait(false);
        await ledger.UpdateAsync(new CompanyUpdateRequest(contentId, Status: "zurueckgenommen", Rationale: reason ?? "Vom Inhaber zurückgenommen"), CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Ruecknahme, "Rücknahme " + content.Title, new JsonObject
        {
            ["inhalt"] = contentId, ["commit"] = commit, ["grund"] = reason,
        }), CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        await AdjustAutonomyAsync(ledger, cancellationToken).ConfigureAwait(false);
        return commit ?? "ohne-git";
    }

    /// <summary>Earned autonomy: more than one rollback among the last ten publications drops the website to approval before publication.</summary>
    private static async Task AdjustAutonomyAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        var published = await ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"journal","filter":[{"feld":"operation","op":"ist","wert":"status:veroeffentlicht"},{"feld":"zeit","op":"letzte_tage","wert":30}],"mass":"anzahl"}"""), cancellationToken).ConfigureAwait(false);
        var rollbacks = await ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"ruecknahme","filter":[{"feld":"erstellt","op":"letzte_tage","wert":30}],"mass":"anzahl"}"""), cancellationToken).ConfigureAwait(false);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        if (firm is null || (firm.Number("autonomiestufe") ?? 2) < 2) return;
        if (rollbacks.Value >= 2 && rollbacks.Value / Math.Max(1, published.Value ?? 1) > 0.1)
        {
            await ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Data: new JsonObject { ["autonomiestufe"] = 1 },
                Rationale: $"Verdiente Autonomie: {rollbacks.Value} Rücknahmen bei {published.Value} Veröffentlichungen in 30 Tagen. Veröffentlichungen brauchen wieder die Freigabe des Inhabers."),
                CompanyActor.Host("Governance"), cancellationToken).ConfigureAwait(false);
        }
    }

    // ── Counter-check ──────────────────────────────────────────────────

    private async Task<(string Verdict, string Reason)> ReviewClaimAsync(SqliteCompanyLedger ledger, CompanyObject claim, CancellationToken cancellationToken)
    {
        var excerpts = new StringBuilder();
        foreach (var id in claim.List("belege"))
        {
            var evidence = await ledger.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (evidence is null) continue;
            excerpts.Append("### ").Append(id).Append(" (").Append(evidence.Kind).Append(")\n");
            var text = await EvidenceTextAsync(ledger, evidence, claim.Text("wortlaut") ?? claim.Title, cancellationToken).ConfigureAwait(false);
            excerpts.Append(text).Append("\n\n");
            if (excerpts.Length > 14_000) break;
        }
        if (excerpts.Length == 0) return ("nein", "Keine lesbaren Belege.");
        var prompt = $$"""
            Du prüfst eine Aussage ausschließlich anhand der folgenden Belegauszüge. Nutze kein Vorwissen.
            Aussage: „{{claim.Text("wortlaut")}}“

            Belegauszüge:
            {{excerpts}}

            Antworte nur mit einem JSON-Objekt: {"urteil":"ja|teilweise|nein","stelle":"kurze Fundstelle oder leer","begruendung":"ein Satz"}
            ja = die Auszüge tragen die Aussage vollständig; teilweise = nur zum Teil oder ungenau; nein = nicht belegt oder widersprochen.
            """;
        try
        {
            // The budget covers the model's reasoning before the JSON; a cut-off or malformed answer gets one more attempt.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var answer = await model.AskAsync(prompt, attempt == 0 ? 3000 : 6000, cancellationToken).ConfigureAwait(false);
                if (CompanyModelClient.ExtractJson(answer) is { } json && json.TryGetProperty("urteil", out var verdict) && verdict.ValueKind == JsonValueKind.String
                    && verdict.GetString()!.Trim().ToLowerInvariant() is "ja" or "teilweise" or "nein")
                {
                    var reason = (json.TryGetProperty("begruendung", out var why) ? why.GetString() : null) ?? string.Empty;
                    var place = json.TryGetProperty("stelle", out var where) ? where.GetString() : null;
                    return (verdict.GetString()!.Trim().ToLowerInvariant(), string.IsNullOrWhiteSpace(place) ? reason : reason + " (" + place + ")");
                }
            }
            return ("teilweise", "Die Gegenprüfung lieferte kein auswertbares Urteil.");
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or InvalidDataException or TaskCanceledException)
        {
            CompanyLog.Failed(logger, "Gegenprüfung " + claim.Id, exception);
            return ("teilweise", "Die Gegenprüfung war nicht möglich: " + exception.Message);
        }
    }

    private static async Task<string> EvidenceTextAsync(SqliteCompanyLedger ledger, CompanyObject evidence, string claim, CancellationToken cancellationToken)
    {
        string? text = evidence.Kind switch
        {
            CompanyKinds.Beleg when evidence.Text("pfad") is { } relative && File.Exists(Path.Combine(ledger.DirectoryPath, relative))
                => await File.ReadAllTextAsync(Path.Combine(ledger.DirectoryPath, relative), cancellationToken).ConfigureAwait(false),
            CompanyKinds.Quelle when evidence.Text("snapshot") is { } snapshot && File.Exists(Path.Combine(ledger.DirectoryPath, snapshot))
                => await File.ReadAllTextAsync(Path.Combine(ledger.DirectoryPath, snapshot), cancellationToken).ConfigureAwait(false),
            CompanyKinds.Erkenntnis => evidence.Text("aussage"),
            CompanyKinds.Publikation => evidence.Text("zusammenfassung"),
            _ => evidence.Title,
        };
        return Excerpt(text ?? string.Empty, claim, 4000);
    }

    /// <summary>Windows around the words of the claim, so long evidence files fit the review prompt.</summary>
    internal static string Excerpt(string text, string claim, int maximum)
    {
        if (text.Length <= maximum) return text;
        var words = claim.Split([' ', ',', '.', '„', '“', '"', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(static word => word.Length > 3).Select(static word => word.ToLowerInvariant()).Distinct().Take(12).ToArray();
        var lower = text.ToLowerInvariant();
        var windows = new List<(int Start, int End)>();
        foreach (var word in words)
        {
            var index = lower.IndexOf(word, StringComparison.Ordinal);
            if (index < 0) continue;
            windows.Add((Math.Max(0, index - 300), Math.Min(text.Length, index + 500)));
        }
        if (windows.Count == 0) return text[..maximum];
        var builder = new StringBuilder();
        foreach (var (start, end) in windows.OrderBy(static item => item.Start))
        {
            if (builder.Length > maximum) break;
            builder.Append('…').Append(text[start..end]).Append("…\n");
        }
        return builder.ToString();
    }

    // ── Host commits ───────────────────────────────────────────────────

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> RepositoryLocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Commits with Missum trailers: everything in the repository, or only the given paths. Commits of one
    /// repository never overlap (worker, owner rollback, export). Returns the commit hash or null without changes/git.
    /// </summary>
    public static async Task<string?> CommitAsync(string repository, string subject, IReadOnlyList<(string Key, string Value)> trailers, CancellationToken cancellationToken,
        string? author = null, IReadOnlyList<string>? paths = null)
    {
        if (!Directory.Exists(Path.Combine(repository, ".git"))) return null;
        var gate = RepositoryLocks.GetOrAdd(Path.GetFullPath(repository), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string[] scope = paths is { Count: > 0 } ? ["--", .. paths] : [];
            var status = await CompanyProcess.GitAsync(repository, cancellationToken, ["status", "--porcelain", .. scope]).ConfigureAwait(false);
            if (!status.Succeeded || string.IsNullOrWhiteSpace(status.Output)) return null;
            var add = await CompanyProcess.GitAsync(repository, cancellationToken, ["add", "-A", .. scope]).ConfigureAwait(false);
            if (!add.Succeeded) throw new InvalidOperationException("git add schlug fehl: " + Tail(add.Error, 400));
            var message = new StringBuilder(subject).Append("\n\n");
            foreach (var (key, value) in trailers) message.Append(key).Append(": ").Append(value).Append('\n');
            var commit = await CompanyProcess.GitAsync(repository, cancellationToken,
                ["-c", "user.name=" + (string.IsNullOrWhiteSpace(author) ? "Missum Unternehmen" : author.Trim()), "-c", "user.email=ai@missum.local",
                 "commit", "-q", "--no-verify", "-m", message.ToString(), .. scope]).ConfigureAwait(false);
            if (!commit.Succeeded) throw new InvalidOperationException("git commit schlug fehl: " + Tail(commit.Error + commit.Output, 400));
            var head = await CompanyProcess.GitAsync(repository, cancellationToken, "rev-parse", "HEAD").ConfigureAwait(false);
            return head.Succeeded ? head.Output.Trim() : null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>True when a git repository has uncommitted changes (of the owner, before a company task starts).</summary>
    public static async Task<bool> IsDirtyAsync(string repository, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(repository, ".git"))) return false;
        var status = await CompanyProcess.GitAsync(repository, cancellationToken, "status", "--porcelain").ConfigureAwait(false);
        return status.Succeeded && !string.IsNullOrWhiteSpace(status.Output);
    }

    public static string ContentFolder(string site, CompanyObject content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var slug = content.Text("slug") ?? CompanyDirectory.Slug(content.Title);
        return Path.Combine(site, "content", FolderFor(content.Text("art") ?? "sonstiges"), CompanyDirectory.Slug(slug));
    }

    public static async Task<string> HashFolderAsync(string folder, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(static item => item, StringComparer.Ordinal))
        {
            var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (relative == "meta.json")
            {
                // The publication status itself is not part of the reviewed content.
                // Fields the host sets at publication (status, record ID, author, licence) are not part of the reviewed content.
                if (JsonNode.Parse(bytes) is JsonObject meta)
                {
                    foreach (var field in new[] { "status", "akte", "autor", "lizenz" }) meta.Remove(field);
                    bytes = Encoding.UTF8.GetBytes(CompanyHashing.Canonical(meta));
                }
            }
            builder.Append(relative).Append(':').Append(CompanyHashing.Sha256(bytes)).Append('\n');
        }
        return CompanyHashing.Sha256(builder.ToString());
    }

    private static async Task CreateRepairAsync(SqliteCompanyLedger ledger, CompanyObject content, string problem, CancellationToken cancellationToken, string? taskProblem = null)
    {
        await RecordFindingAsync(ledger, content.Id, "veroeffentlichung", problem, cancellationToken).ConfigureAwait(false);
        var title = "Reparatur: " + Shorten(content.Title, 120);
        // One open repair per content: a repeated failure is already covered by the open task and its new finding.
        var open = await ledger.ListAsync(CompanyKinds.Aufgabe, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (open.Any(item => item.Title == title && item.Status is "offen" or "laeuft" or "blockiert")) return;
        var website = await WebsiteAsync(ledger, cancellationToken).ConfigureAwait(false);
        var area = (await CompanyService.AreasAsync(ledger, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => CompanyPolicy.IsUnder(item.Path, website));
        await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aufgabe, title, new JsonObject
        {
            // Short enough that the management can still add its own instructions within the 4000-character limit.
            ["beschreibung"] = $"Der Inhalt {content.Id} konnte nicht veröffentlicht werden. {Shorten(taskProblem ?? problem, 1200)} Behebe die Ursache, prüfe mit site.check und reiche ihn erneut mit company.publish_request (inhalt={content.Id}) ein.",
            ["rang"] = 2, ["rolle"] = "Redaktion", ["bereich"] = area?.Id,
        }, Links: [new CompanyLinkTarget("betrifft", content.Id)]), CompanyActor.Host("Prüfung"), cancellationToken).ConfigureAwait(false);
    }

    public static async Task RecordFindingAsync(SqliteCompanyLedger ledger, string? objectId, string rule, string description, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var data = new JsonObject { ["regel"] = rule, ["schwere"] = "fehler", ["beschreibung"] = Shorten(description, 1900) };
        if (objectId is not null && await ledger.GetAsync(objectId, cancellationToken).ConfigureAwait(false) is not null) data["objekt"] = objectId;
        // A recurring problem (daily checks, repeated refusals) stays one open finding instead of flooding the inbox.
        var open = await ledger.ListAsync(CompanyKinds.Befund, status: "offen", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (open.Any(item => item.Text("regel") == rule && item.Text("objekt") == data["objekt"]?.GetValue<string>()
            && item.Text("beschreibung") == data["beschreibung"]!.GetValue<string>()))
            return;
        await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Befund, Shorten(rule + ": " + description, 180), data), CompanyActor.Host("Prüfung"), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(string path, JsonObject value, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, value.ToJsonString(Indented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    private static string Tail(string text, int maximum) => text.Length <= maximum ? text : "…" + text[^maximum..];

    private static string Shorten(string text, int maximum) => CompanyToolExecutor.Shorten(text, maximum);

    internal static string Today() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
