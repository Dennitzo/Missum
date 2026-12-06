using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>How a session belongs to a company: the management's planning session or a bound task session.</summary>
public sealed record CompanySessionContext(
    SqliteCompanyLedger Ledger,
    CompanyDescriptor Company,
    bool IsManagement,
    string? TaskId,
    CompanyArea? Area,
    string Role,
    IReadOnlyList<CompanyArea> Areas,
    bool Unattended,
    IReadOnlyCollection<string>? Grants = null,
    int Autonomy = 1)
{
    public CompanyPolicyContext PolicyContext => new(IsManagement, Area, Areas, SelfImprovementTool.Repository, Unattended, Ledger.DirectoryPath, AppContext.BaseDirectory, Grants, Autonomy);
}

/// <summary>
/// What the owner decides when founding a company. Nothing here is specific to one company. <paramref name="Home"/>
/// is the folder of the company's project in the mode „Unternehmensführung“; Missum creates nothing inside it.
/// The company's work happens in existing projects of the other modes, approved later in the settings.
/// </summary>
public sealed record CompanyFounding(
    string Name,
    string Purpose,
    string Home,
    string? Author = null,
    string? LegalStatus = null,
    string? ContentLicense = null,
    string? CodeLicense = null,
    int Autonomy = 1);

/// <summary>
/// Owns the company records of the mode „Unternehmensführung“: opens ledgers per company, resolves which company
/// a chat session works for, founds companies and carries out the owner's actions from the user interface.
/// </summary>
public sealed class CompanyService(IChatRepository chats, ILogger<CompanyService> logger, AssistantRuntimeProfile? profile = null) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, SqliteCompanyLedger> _ledgers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, string?> _sessionCompany = new();
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _unattended = new();

    /// <summary>
    /// Company records live next to the app data of the running profile, so isolated profiles and smokes never
    /// touch the records of the default profile. MISSUM_COMPANY_ROOT overrides this.
    /// </summary>
    public CompanyDirectory Directory { get; } = new(Environment.GetEnvironmentVariable("MISSUM_COMPANY_ROOT") is { Length: > 0 } root ? root
        : profile is not null ? Path.Combine(profile.DataDirectory, "Companies") : CompanyDirectory.DefaultRoot);

    /// <summary>App data of the running profile (tool evidence „ev-…“ of the runs lives there), null without a profile.</summary>
    public string? DataDirectory => profile?.DataDirectory;

    /// <summary>Raised with the company id after every change the UI should show.</summary>
    public event Action<string>? Changed;

    public void NotifyChanged(string companyId) => Changed?.Invoke(companyId);

    public async Task<SqliteCompanyLedger> OpenAsync(string companyId, CancellationToken cancellationToken = default)
    {
        if (_ledgers.TryGetValue(companyId, out var cached)) return cached;
        await _openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ledgers.TryGetValue(companyId, out cached)) return cached;
            var ledger = await Directory.OpenAsync(companyId, cancellationToken).ConfigureAwait(false);
            _ledgers[companyId] = ledger;
            return ledger;
        }
        finally
        {
            _openGate.Release();
        }
    }

    public async Task<SqliteCompanyLedger?> ForHeadquartersAsync(string? workspace, CancellationToken cancellationToken = default) =>
        Directory.FindByHeadquarters(workspace) is { } company ? await OpenAsync(company.Id, cancellationToken).ConfigureAwait(false) : null;

    public async Task<CompanySessionContext?> ResolveSessionAsync(Guid sessionId, bool unattended = false, CancellationToken cancellationToken = default)
    {
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null) return null;
        if (session.ChatMode == ChatMode.Management)
        {
            var company = Directory.FindByHeadquarters(session.CodingWorkspacePath);
            if (company is null) return null;
            var ledger = await OpenAsync(company.Id, cancellationToken).ConfigureAwait(false);
            var areas = await AreasAsync(ledger, cancellationToken).ConfigureAwait(false);
            var headquarters = new CompanyArea("FIRMA", company.Name, company.Headquarters, "lesen", null);
            return new CompanySessionContext(ledger, company, true, null, headquarters, "Geschäftsführung", areas, unattended,
                unattended ? await GrantsAsync(ledger, cancellationToken).ConfigureAwait(false) : null, await AutonomyAsync(ledger, cancellationToken).ConfigureAwait(false));
        }
        if (_sessionCompany.TryGetValue(sessionId, out var knownCompany) && knownCompany is null) return null;
        foreach (var company in Directory.List())
        {
            if (knownCompany is not null && company.Id != knownCompany) continue;
            var ledger = await OpenAsync(company.Id, cancellationToken).ConfigureAwait(false);
            if (await ledger.SessionBindingAsync(sessionId.ToString("D"), cancellationToken).ConfigureAwait(false) is not { } binding) continue;
            _sessionCompany[sessionId] = company.Id;
            var areas = await AreasAsync(ledger, cancellationToken).ConfigureAwait(false);
            var area = areas.FirstOrDefault(item => item.Id == binding.AreaId);
            // A project session („Firma · Projekt“) is bound to its project, not to a task: it has no task of its own.
            var taskId = CompanyKinds.FromId(binding.TaskId)?.Kind == CompanyKinds.Aufgabe ? binding.TaskId : null;
            return new CompanySessionContext(ledger, company, false, taskId, area, binding.Role ?? "Ausführung", areas, unattended,
                unattended ? await GrantsAsync(ledger, cancellationToken).ConfigureAwait(false) : null, await AutonomyAsync(ledger, cancellationToken).ConfigureAwait(false));
        }
        _sessionCompany[sessionId] = null;
        return null;
    }

    /// <summary>The company's autonomy level (0–2, default 1) from the founding record.</summary>
    public static async Task<int> AutonomyAsync(ICompanyLedger ledger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var level = (await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false))?.Number("autonomiestufe") ?? 1;
        return (int)Math.Clamp(Math.Round(level), 0, 2);
    }

    /// <summary>Permissions the owner agreed to: accepted requests that carry a permission key.</summary>
    public static async Task<IReadOnlyCollection<string>> GrantsAsync(ICompanyLedger ledger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return (await ledger.ListAsync(CompanyKinds.Anfrage, status: "angenommen", cancellationToken: cancellationToken).ConfigureAwait(false))
            .Select(static request => request.Text("berechtigung")).OfType<string>().Where(static key => key.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A company run hit a rule the owner can lift: instead of a blockade the owner gets a request in his inbox
    /// („Zustimmung nötig“). One request per permission – an open one is not repeated, a rejected one is reported
    /// back with the owner's answer. Returns the message for the model.
    /// </summary>
    public static async Task<string> RequestPermissionAsync(CompanySessionContext context, CompanyPolicyRefusal refusal, string toolName, string arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(refusal);
        var permission = refusal.Permission ?? throw new ArgumentException("Die Ablehnung hat keine Berechtigung.", nameof(refusal));
        var ledger = context.Ledger;
        var requests = (await ledger.ListAsync(CompanyKinds.Anfrage, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(item => string.Equals(item.Text("berechtigung"), permission, StringComparison.OrdinalIgnoreCase)).ToList();
        if (requests.FirstOrDefault(static item => item.Status == "offen") is { } open)
            return $"{refusal.Reason} Die Berechtigung ist beim Inhaber bereits angefragt ({open.Id}). Arbeite bis zu seiner Antwort mit erlaubten Mitteln weiter; nach seiner Zustimmung funktioniert derselbe Schritt.";
        if (requests.Where(static item => item.Status == "abgelehnt").MaxBy(static item => item.CreatedSeq) is { } rejected)
            return $"{refusal.Reason} Der Inhaber hat diese Berechtigung abgelehnt ({rejected.Id}{(rejected.Text("antwort") is { Length: > 0 } answer ? ": " + answer : string.Empty)}). Löse die Aufgabe mit erlaubten Mitteln.";
        var who = context.TaskId is { } task ? "Der Lauf von " + task : context.IsManagement ? "Die Geschäftsführung" : "Ein Firmenlauf";
        var call = CompanyToolExecutor.Shorten(arguments, 1600);
        var created = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, CompanyToolExecutor.Shorten("Berechtigung: " + (refusal.Request ?? permission), 180), new JsonObject
        {
            ["art"] = "zustimmung",
            ["gegenstand"] = $"{who}{(context.Area is { } area ? " im Projekt " + area.Name : string.Empty)} möchte {refusal.Request ?? permission}.\n"
                + $"Werkzeug: {toolName}\nAufruf: {call}\n\nRegel: {refusal.Reason}\n\nMit „Zustimmen“ gilt die Berechtigung für alle weiteren Läufe der Firma.",
            ["berechtigung"] = permission,
        }, Links: context.TaskId is { } taskId ? new[] { new CompanyLinkTarget("betrifft", taskId) } : null,
            IdempotencyKey: "berechtigung:" + permission.ToLowerInvariant()), CompanyActor.Host("Richtlinie"), cancellationToken).ConfigureAwait(false);
        return $"{refusal.Reason} Missum hat den Inhaber um diese Berechtigung gebeten ({created.Value.Id}, Posteingang). Arbeite bis zu seiner Antwort mit erlaubten Mitteln weiter; nach seiner Zustimmung funktioniert derselbe Schritt.";
    }

    /// <summary>Sessions whose runs the operation service started without the owner watching.</summary>
    public void MarkUnattended(Guid sessionId, bool unattended)
    {
        if (unattended) _unattended[sessionId] = 1;
        else _unattended.TryRemove(sessionId, out _);
    }

    public bool IsUnattended(Guid sessionId) => _unattended.ContainsKey(sessionId);

    private readonly ConcurrentDictionary<string, byte> _ownerDirectiveRuns = new(StringComparer.Ordinal);

    /// <summary>
    /// The owner's Weisung from the management's session window is being worked on. It runs whether or not the
    /// company's operation is started, so the operation card shows it separately.
    /// </summary>
    public void MarkOwnerDirectiveRun(string companyId, bool active)
    {
        if (active) _ownerDirectiveRuns[companyId] = 1;
        else if (!_ownerDirectiveRuns.TryRemove(companyId, out _)) return;
        NotifyChanged(companyId);
    }

    public bool OwnerDirectiveRunActive(string companyId) => _ownerDirectiveRuns.ContainsKey(companyId);

    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> _ownerOrders = new();

    /// <summary>
    /// A prompt of the owner in a company session of a project (ChatGPT, Codex, Claude Science) is a work order
    /// with priority 1: booked as a Weisung „in_arbeit“, carried out right there in the owner's run, and settled
    /// when that run ends – done, back to the management if it failed, discarded if the owner stopped it.
    /// </summary>
    public async Task<CompanyObject> IssueOwnerOrderAsync(CompanySessionContext context, Guid sessionId, string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var place = context.TaskId is null ? $"des Projekts {context.Area?.Name}" : $"der Aufgabe {context.TaskId} (Projekt {context.Area?.Name})";
        var text = $"Arbeitsauftrag des Inhabers in der Firmensitzung {place}: {prompt.Trim()}";
        var order = await IssueDirectiveAsync(context.Ledger, text.Length > 3900 ? text[..3900] : text, 1, cancellationToken).ConfigureAwait(false);
        await context.Ledger.UpdateAsync(new CompanyUpdateRequest(order.Id, Status: "in_arbeit", Data: new JsonObject { ["sitzung"] = sessionId.ToString("D") },
            Rationale: "Wird direkt in der Firmensitzung ausgeführt"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
        _ownerOrders.GetOrAdd(sessionId, static _ => new ConcurrentQueue<string>()).Enqueue(order.Id);
        NotifyChanged(context.Ledger.CompanyId);
        return order;
    }

    /// <summary>
    /// A prompt of the owner in the management's session window is a binding Weisung, worked on in that run. The
    /// same text sent again (e.g. after stopping the run) continues the open Weisung instead of creating a duplicate.
    /// </summary>
    public async Task<CompanyObject> IssueManagementDirectiveAsync(CompanySessionContext context, Guid sessionId, string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = prompt.Trim();
        if (text.Length > 3900) text = text[..3900];
        var open = (await context.Ledger.ListAsync(CompanyKinds.Weisung, cancellationToken: cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Status is "offen" or "in_arbeit" && string.Equals(item.Text("text"), text, StringComparison.Ordinal));
        var directive = open ?? await IssueDirectiveAsync(context.Ledger, text, 1, cancellationToken).ConfigureAwait(false);
        var session = sessionId.ToString("D");
        if (directive.Status != "in_arbeit" || directive.Text("sitzung") != session)
            await context.Ledger.UpdateAsync(new CompanyUpdateRequest(directive.Id, Status: directive.Status != "in_arbeit" ? "in_arbeit" : null,
                Data: new JsonObject { ["sitzung"] = session },
                Rationale: "Im Sitzungsfenster der Geschäftsführung erteilt; die Geschäftsführung bearbeitet sie in diesem Lauf"),
                CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
        _ownerOrders.GetOrAdd(sessionId, static _ => new ConcurrentQueue<string>()).Enqueue(directive.Id);
        MarkOwnerDirectiveRun(context.Ledger.CompanyId, true);
        return directive;
    }

    private readonly ConcurrentDictionary<Guid, byte> _ownerCancelled = new();

    /// <summary>The owner stopped the run of this session himself (not the company's „Anhalten“ or closing Missum).</summary>
    public void NoteOwnerCancel(Guid sessionId) => _ownerCancelled[sessionId] = 1;

    /// <summary>A resumed run continues this order; its end settles it like the original run.</summary>
    public void TrackOwnerOrder(Guid sessionId, string orderId)
    {
        var queue = _ownerOrders.GetOrAdd(sessionId, static _ => new ConcurrentQueue<string>());
        if (!queue.Contains(orderId)) queue.Enqueue(orderId);
    }

    /// <summary>
    /// Work orders and Weisungen the owner gave by prompt in a company session that are still being worked on,
    /// highest priority and oldest first. After a restart they continue in their session before the company's own work.
    /// </summary>
    public static async Task<IReadOnlyList<CompanyObject>> OwnerOrdersInProgressAsync(ICompanyLedger ledger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return (await ledger.ListAsync(CompanyKinds.Weisung, status: "in_arbeit", cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(static item => Guid.TryParse(item.Text("sitzung"), out _))
            .OrderBy(static item => item.Number("prioritaet") ?? 1).ThenBy(static item => item.CreatedSeq).ToList();
    }

    /// <summary>
    /// Orders whose session the owner deleted are withdrawn: deleting the session is the owner's decision against
    /// the order, so the company neither continues it nor takes it over. Returns the withdrawn orders.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DropOrdersOfDeletedSessionsAsync(ICompanyLedger ledger, Func<Guid, Task<bool>> sessionExists, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(sessionExists);
        var dropped = new List<string>();
        foreach (var order in await OwnerOrdersInProgressAsync(ledger, cancellationToken).ConfigureAwait(false))
        {
            if (await sessionExists(Guid.Parse(order.Text("sitzung")!)).ConfigureAwait(false)) continue;
            await ledger.UpdateAsync(new CompanyUpdateRequest(order.Id, Status: "verworfen",
                Rationale: "Die Sitzung des Auftrags wurde vom Inhaber gelöscht; der Auftrag entfällt"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
            dropped.Add(order.Id);
        }
        return dropped;
    }

    /// <summary>Settles the oldest open work order or Weisung of the session when the owner's run ends.</summary>
    public async Task SettleOwnerOrderAsync(CompanySessionContext context, Guid sessionId, string runStatus, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.IsManagement) MarkOwnerDirectiveRun(context.Ledger.CompanyId, false);
        var ownerCancelled = _ownerCancelled.TryRemove(sessionId, out _);
        string? orderId = null;
        if (_ownerOrders.TryGetValue(sessionId, out var queue)) queue.TryDequeue(out orderId);
        // After a restart the in-memory queue is empty: the record knows the session of the order.
        orderId ??= (await OwnerOrdersInProgressAsync(context.Ledger, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Text("sitzung") == sessionId.ToString("D"))?.Id;
        if (orderId is null) return;
        if (await context.Ledger.GetAsync(orderId, cancellationToken).ConfigureAwait(false) is not { Status: "in_arbeit" }) return;
        // Interrupted by the company's „Anhalten“ or by closing Missum, not by the owner: the order stays in
        // progress and the next start continues it in its session.
        if (runStatus == "abgebrochen" && !ownerCancelled) return;
        string status, rationale;
        if (context.IsManagement)
        {
            // A Weisung with open tasks closes with its last task; otherwise the run that worked on it settles it.
            // A stopped or failed run leaves it open, so the management takes it up instead of losing it.
            var openTasks = (await context.Ledger.ListAsync(CompanyKinds.Aufgabe, cancellationToken: cancellationToken).ConfigureAwait(false))
                .Any(item => item.Text("weisung") == orderId && item.Status is "offen" or "laeuft" or "blockiert");
            if (runStatus == "beendet" && openTasks) return;
            (status, rationale) = runStatus == "beendet"
                ? ("erledigt", "Im Sitzungsfenster der Geschäftsführung umgesetzt")
                : ("offen", runStatus == "abgebrochen" ? "Lauf vom Inhaber angehalten; die Weisung bleibt bindend" : "Der Lauf schlug fehl; die Geschäftsführung plant die Weisung erneut");
        }
        else
        {
            (status, rationale) = runStatus switch
            {
                "beendet" => ("erledigt", "In der Firmensitzung ausgeführt"),
                "abgebrochen" => ("verworfen", "Vom Inhaber angehalten"),
                _ => ("offen", "Der Lauf in der Firmensitzung schlug fehl; die Geschäftsführung übernimmt den Auftrag"),
            };
        }
        await context.Ledger.UpdateAsync(new CompanyUpdateRequest(orderId, Status: status, Rationale: rationale), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
        NotifyChanged(context.Ledger.CompanyId);
    }

    /// <summary>Forget cached "not a company session" answers after a new binding.</summary>
    public void ForgetSession(Guid sessionId) => _sessionCompany.TryRemove(sessionId, out _);

    public static async Task<IReadOnlyList<CompanyArea>> AreasAsync(ICompanyLedger ledger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var areas = await ledger.ListAsync(CompanyKinds.Bereich, cancellationToken: cancellationToken).ConfigureAwait(false);
        return areas.Where(static item => !string.IsNullOrWhiteSpace(item.Text("pfad")))
            .Select(static item => new CompanyArea(item.Id, item.Title, item.Text("pfad")!, item.Text("rechte") ?? "voll", item.Text("modus")))
            .ToList();
    }

    public async Task<SqliteCompanyLedger> FoundAsync(CompanyFounding founding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(founding);
        if (!System.IO.Directory.Exists(founding.Home)) throw new CompanyValidationException($"Den Projektordner {founding.Home} gibt es nicht.");
        var ledger = await Directory.CreateAsync(founding.Name, founding.Home, cancellationToken).ConfigureAwait(false);
        _ledgers[ledger.CompanyId] = ledger;
        var owner = CompanyActor.Owner;
        await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Firma, founding.Name.Trim(),
            CompanyDirectory.FoundingData(founding.Name, founding.Purpose, founding.Author, founding.LegalStatus,
                founding.ContentLicense, founding.CodeLicense, founding.Autonomy), Rationale: "Gründung"), owner, cancellationToken).ConfigureAwait(false);
        await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Richtlinie, "Geschäftsordnung v1", new JsonObject
        {
            ["version"] = "1",
            ["text"] = Geschaeftsordnung(founding, website: false),
        }, Rationale: "Gründung"), owner, cancellationToken).ConfigureAwait(false);
        await ledger.WriteMetaAsync("betrieb", "angehalten", CompanyActor.Host(), cancellationToken).ConfigureAwait(false);
        CompanyLog.Info(logger, "Firma " + founding.Name + " gegründet");
        NotifyChanged(ledger.CompanyId);
        return ledger;
    }

    // ── Owner actions from the user interface ───────────────────────────

    public async Task<CompanyObject> IssueDirectiveAsync(SqliteCompanyLedger ledger, string text, int priority = 1, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var title = text.Trim().Split('\n')[0];
        if (title.Length > 120) title = title[..117] + "…";
        var result = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, title,
            new JsonObject { ["text"] = text.Trim(), ["prioritaet"] = priority }), CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        NotifyChanged(ledger.CompanyId);
        return result.Value;
    }

    /// <summary>
    /// Accepts, rejects or answers an open request. An accepted proposal is written first – if it cannot be
    /// written, the request stays open with the reason – and an accepted approval takes effect: a publication is
    /// queued, an initiative the owner checks is reached, a task becomes released.
    /// </summary>
    public async Task AnswerRequestAsync(SqliteCompanyLedger ledger, string requestId, string status, string? answer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var request = await ledger.GetAsync(requestId, cancellationToken).ConfigureAwait(false)
            ?? throw new CompanyValidationException($"Anfrage {requestId} gibt es nicht.");
        if (request.Kind != CompanyKinds.Anfrage) throw new CompanyValidationException($"{requestId} ist keine Anfrage.");
        if (request.Status != "offen") throw new CompanyValidationException($"{requestId} ist bereits {request.Status}.");
        if (status == "angenommen") await ApplyProposalAsync(ledger, request, "angenommen durch den Inhaber", byOwner: true, cancellationToken).ConfigureAwait(false);
        var data = new JsonObject();
        if (!string.IsNullOrWhiteSpace(answer)) data["antwort"] = answer.Trim();
        await ledger.UpdateAsync(new CompanyUpdateRequest(requestId, Status: status, Data: data, Rationale: answer), CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        if (status == "angenommen")
        {
            foreach (var link in await ledger.LinksAsync(requestId, cancellationToken).ConfigureAwait(false))
            {
                if (link.FromId != requestId || link.Relation != "betrifft") continue;
                var target = await ledger.GetAsync(link.ToId, cancellationToken).ConfigureAwait(false);
                switch (request.Text("art"), target)
                {
                    case ("veroeffentlichung", { Kind: CompanyKinds.Inhalt }):
                        await CompanySitePipeline.EnqueuePublicationAsync(ledger, link.ToId, cancellationToken).ConfigureAwait(false);
                        break;
                    case ("zustimmung", { Kind: CompanyKinds.Vorhaben, Status: "aktiv" } initiative):
                        await ledger.UpdateAsync(new CompanyUpdateRequest(initiative.Id, Status: "erreicht", Rationale: $"Erfolgskriterium vom Inhaber bestätigt ({requestId})"),
                            CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
                        break;
                    case ("zustimmung", { Kind: CompanyKinds.Aufgabe } task) when task.Status is "offen" or "blockiert":
                        await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Data: new JsonObject { ["freigegeben"] = true }, Rationale: $"Vom Inhaber freigegeben ({requestId})"),
                            CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }
        NotifyChanged(ledger.CompanyId);
    }

    /// <summary>Proposal kinds that become valid after an unopposed objection period; all others need the owner's yes.</summary>
    public static IReadOnlyList<string> ObjectionKinds { get; } = ["sparte", "rolle", "ziel", "vorhaben"];

    /// <summary>
    /// Turns an accepted proposal into the proposed object, written by the host on the owner's behalf. Rules of
    /// procedure, new projects and autonomy apply only with the owner's explicit yes. A new rule with the title of
    /// a valid one replaces it.
    /// </summary>
    public static async Task<CompanyObject?> ApplyProposalAsync(ICompanyLedger ledger, CompanyObject request, string reason, bool byOwner, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Text("art") != "vorschlag" || request.Text("vorschlag_art") is not { } kind) return null;
        if (!byOwner && !ObjectionKinds.Contains(kind, StringComparer.Ordinal)) return null;
        var data = request.Data["vorschlag_daten"] is JsonObject proposed ? (JsonObject)proposed.DeepClone() : [];
        var title = data["titel"]?.GetValue<string>() ?? request.Title;
        data.Remove("titel");
        var owner = CompanyActor.Host("Inhaberbeschluss");
        if (kind == "autonomie")
        {
            if (!CompanyValidation.TryGetNumber(data["autonomiestufe"], out var level) || level is < 0 or > 2 || Math.Abs(level - Math.Round(level)) > 1e-9)
                throw new CompanyValidationException("Ein Autonomie-Vorschlag braucht vorschlag_daten {\"autonomiestufe\": 0, 1 oder 2}.");
            return (await ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Data: new JsonObject { ["autonomiestufe"] = (int)level }, Rationale: reason + " (" + request.Id + ")",
                IdempotencyKey: "vorschlag:" + request.Id), CompanyActor.Owner, cancellationToken).ConfigureAwait(false)).Value;
        }
        if (kind == "projekt")
        {
            // A new project of the company: folder under the owner's project folder, approved with full rights, no commits.
            var project = await CompanyProjects.CreateAsync(ledger, data["modus"]?.GetValue<string>() ?? string.Empty, title, data["zweck"]?.GetValue<string>(),
                owner, reason + " (" + request.Id + ")", cancellationToken).ConfigureAwait(false);
            await ledger.UpdateAsync(new CompanyUpdateRequest(project.Id, AddLinks: [new CompanyLinkTarget("beantwortet", request.Id)]), owner, cancellationToken).ConfigureAwait(false);
            return project;
        }
        var target = kind switch
        {
            "sparte" => CompanyKinds.Sparte,
            "rolle" => CompanyKinds.Rolle,
            "ziel" => CompanyKinds.Ziel,
            "richtlinie" => CompanyKinds.Richtlinie,
            "vorhaben" => CompanyKinds.Vorhaben,
            _ => null,
        };
        if (target is null) return null;
        var created = await ledger.CreateAsync(new CompanyCreateRequest(target, title, data,
            Links: [new CompanyLinkTarget("beantwortet", request.Id)], Rationale: reason, IdempotencyKey: "vorschlag:" + request.Id), owner, cancellationToken).ConfigureAwait(false);
        if (target == CompanyKinds.Richtlinie)
        {
            foreach (var previous in await ledger.ListAsync(CompanyKinds.Richtlinie, status: "gueltig", cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                if (previous.Id == created.Value.Id || !string.Equals(previous.Title.Split(" v")[0], title.Split(" v")[0], StringComparison.OrdinalIgnoreCase)) continue;
                await ledger.UpdateAsync(new CompanyUpdateRequest(previous.Id, Status: "ersetzt", Rationale: "Ersetzt durch " + created.Value.Id,
                    AddLinks: [new CompanyLinkTarget("ersetzt", created.Value.Id)]), owner, cancellationToken).ConfigureAwait(false);
            }
        }
        return created.Value;
    }

    /// <summary>Pins or hides a view, module or area. Owner adjustments bind the model from then on.</summary>
    public async Task SetOwnerFlagAsync(SqliteCompanyLedger ledger, string id, string flag, bool value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (flag is not ("inhaber_angeheftet" or "inhaber_ausgeblendet")) throw new ArgumentOutOfRangeException(nameof(flag));
        await ledger.UpdateAsync(new CompanyUpdateRequest(id, Data: new JsonObject { [flag] = value }), CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        NotifyChanged(ledger.CompanyId);
    }

    public async Task UpdateFirmAsync(SqliteCompanyLedger ledger, JsonObject changes, string? rationale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        await ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Data: changes, Rationale: rationale), CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        NotifyChanged(ledger.CompanyId);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var ledger in _ledgers.Values) await ledger.DisposeAsync().ConfigureAwait(false);
        _ledgers.Clear();
        _openGate.Dispose();
    }

    /// <summary>The standard rules of procedure, filled with the owner's choices (at founding or later in the settings).</summary>
    internal static string Geschaeftsordnung(CompanyFounding founding, int version = 1, bool website = false)
    {
        ArgumentNullException.ThrowIfNull(founding);
        var free = founding.Autonomy switch
        {
            0 => "Frei: Planung, Entscheidungen und Cockpit-Pflege in der Firmenakte sowie das Lesen der freigegebenen Projekte. Jede Aufgabe und jedes neue Projekt braucht die Freigabe des Inhabers"
                + (website ? "; jede Veröffentlichung ebenso." : "."),
            1 => "Frei: alles Interne und Aufgaben in eigenen Sitzungen der freigegebenen Projekte. Neue Projekte nach Zustimmung des Inhabers"
                + (website ? "; Veröffentlichungen auf der Webseite nach seiner Freigabe." : "."),
            _ => "Frei: alles Interne, Aufgaben in eigenen Sitzungen der freigegebenen Projekte und neue Projekte im Unternehmens-Repository"
                + (website ? "; Veröffentlichung auf der eigenen Webseite nach grünen Prüfungen und Gegenprüfung." : "."),
        };
        var licence = founding.ContentLicense is { Length: > 0 } content
            ? $"Inhalte unter {content}" + (founding.CodeLicense is { Length: > 0 } code ? $", Code unter {code}." : ".")
            : founding.CodeLicense is { Length: > 0 } onlyCode ? $"Code unter {onlyCode}; die Lizenz der Inhalte legt der Inhaber fest." : "Lizenzen legt der Inhaber fest.";
        var origin = version <= 1 ? "vom Inhaber bei der Gründung festgelegt" : "vom Inhaber in den Betriebseinstellungen geändert";
        return $"""
            Geschäftsordnung v{version.ToString(System.Globalization.CultureInfo.InvariantCulture)} ({origin})

            1. Die KI führt die Firma als Geschäftsführung. Der Inhaber gibt Weisungen, Richtlinien, Budgets und Freigaben.
            2. {free}
            3. Einspruch (gilt nach 48 Stunden ohne Widerspruch): neue oder aufgelöste Sparten, Rollen und Mandate, Ziele, große Vorhaben.
            4. Zustimmung: Freigabe von Projekten und ihren Rechten (nur der Inhaber), Commits in Projekten (nur wo er sie erlaubt), Außenwirkung über PC und LAN hinaus, Änderungen an Geschäftsordnung, Budget und Autonomie, Löschen in Projekten.
            5. Nie: Schreiben ins Missum-Anwendungsrepository, Einsicht in die eigenen Sitzungen des Inhabers, Schreiben in Meetings, Geld, Konten, Domains, Verträge, Daten Dritter, Computersteuerung, Kanäle nach außen, die der Inhaber nicht freigegeben hat.
            6. Wahrhaftigkeit: keine erfundenen Personen, Zahlen oder Ergebnisse; fiktiver Altbestand ist nie Wissen.
            7. Autor aller Inhalte: {founding.Author ?? founding.Name + " AI"}. {licence}
            """;
    }

    // ── Operating settings (the founding choices, changeable later) ──────

    /// <summary>The settings of a company as the settings tab shows them.</summary>
    public static CompanySettings SettingsOf(CompanyObject firm)
    {
        ArgumentNullException.ThrowIfNull(firm);
        return new CompanySettings(firm.Title, firm.Text("zweck") ?? string.Empty, firm.Text("autor"), firm.Text("rechtsstatus") ?? string.Empty,
            firm.Text("lizenz_inhalte"), firm.Text("lizenz_code"), (int)(firm.Number("autonomiestufe") ?? 1), firm.Text("webseite"),
            (int)(firm.Number("max_eigene_vorhaben") ?? 2), (int)(firm.Number("max_module_je_ansicht") ?? 12),
            (int)(firm.Number("veroeffentlichungen_je_woche") ?? 20), (int)(firm.Number("totmann_tage") ?? 30));
    }

    /// <summary>
    /// Saves changed settings as one owner change of the company record (with the list of changes as rationale).
    /// The website is one of the approved Codex projects; a change that alters the rules of procedure writes a new
    /// version of the Geschäftsordnung, which replaces the old one. Returns the names of the changed settings.
    /// </summary>
    public async Task<IReadOnlyList<string>> UpdateSettingsAsync(SqliteCompanyLedger ledger, CompanySettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.Name) || string.IsNullOrWhiteSpace(settings.Purpose)) throw new CompanyValidationException("Name und Zweck sind Pflicht.");
        if (string.IsNullOrWhiteSpace(settings.LegalStatus)) throw new CompanyValidationException("Der Rechtsstatus ist Pflicht.");
        var website = string.IsNullOrWhiteSpace(settings.Website) ? null : CompanyDirectory.Normalize(settings.Website.Trim());
        if (website is not null && !(await CompanyProjects.BoundAsync(ledger, cancellationToken).ConfigureAwait(false))
                .Any(project => project.Text("modus") == "codex" && string.Equals(project.Text("pfad"), website, StringComparison.OrdinalIgnoreCase)))
            throw new CompanyValidationException("Die Webseite muss ein für die Firma freigegebenes Codex-Projekt sein.");
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false) ?? throw new CompanyValidationException("Die Firma ist noch nicht gegründet.");
        var current = SettingsOf(firm);
        var patch = new JsonObject();
        var changed = new List<string>();
        void Text(string field, string label, string? before, string? after)
        {
            var value = string.IsNullOrWhiteSpace(after) ? null : after.Trim();
            if (string.Equals(before, value, StringComparison.Ordinal)) return;
            patch[field] = value;
            changed.Add(label);
        }
        void Number(string field, string label, int before, int after)
        {
            if (before == after) return;
            patch[field] = after;
            changed.Add(label);
        }
        Text("zweck", "Zweck", current.Purpose, settings.Purpose);
        Text("autor", "Autor", current.Author, settings.Author);
        Text("rechtsstatus", "Rechtsstatus", current.LegalStatus, settings.LegalStatus);
        Text("lizenz_inhalte", "Lizenz der Inhalte", current.ContentLicense, settings.ContentLicense);
        Text("lizenz_code", "Lizenz des Codes", current.CodeLicense, settings.CodeLicense);
        Text("webseite", "Webseite", current.Website, website);
        Number("autonomiestufe", "Autonomiestufe", current.Autonomy, settings.Autonomy);
        Number("max_eigene_vorhaben", "eigene Vorhaben", current.MaxOwnInitiatives, settings.MaxOwnInitiatives);
        Number("max_module_je_ansicht", "Module je Ansicht", current.MaxModulesPerView, settings.MaxModulesPerView);
        Number("veroeffentlichungen_je_woche", "Veröffentlichungen je Woche", current.PublicationsPerWeek, settings.PublicationsPerWeek);
        Number("totmann_tage", "Tage bis zum Pflegebetrieb", current.DeadMansDays, settings.DeadMansDays);
        var name = settings.Name.Trim();
        if (name != current.Name) changed.Insert(0, "Name");
        if (changed.Count == 0) return changed;

        var owner = CompanyActor.Owner;
        var rationale = "Betriebseinstellungen geändert: " + string.Join(", ", changed);
        await ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Title: name != current.Name ? name : null, Data: patch.Count > 0 ? patch : null, Rationale: rationale),
            owner, cancellationToken).ConfigureAwait(false);

        // The rules of procedure quote name, author, licences, autonomy and the website: keep them in step.
        var updated = SettingsOf((await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false))!);
        var rules = (await ledger.ListAsync(CompanyKinds.Richtlinie, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(static item => item.Title.StartsWith("Geschäftsordnung", StringComparison.Ordinal)).ToList();
        var founding = new CompanyFounding(updated.Name, updated.Purpose, string.Empty,
            updated.Author, updated.LegalStatus, updated.ContentLicense, updated.CodeLicense, updated.Autonomy);
        var valid = rules.Where(static item => item.Status == "gueltig").ToList();
        var nextVersion = rules.Count + 1;
        // Compared without the header line (version and origin), so an unchanged wording writes no new version.
        static string Body(string? text) => text is null ? string.Empty : text[(text.IndexOf('\n', StringComparison.Ordinal) + 1)..];
        var hasWebsite = updated.Website is not null;
        var wording = Body(Geschaeftsordnung(founding, nextVersion, hasWebsite));
        if (!valid.Any(item => Body(item.Text("text")) == wording))
        {
            var created = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Richtlinie, "Geschäftsordnung v" + nextVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), new JsonObject
            {
                ["version"] = nextVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), ["text"] = Geschaeftsordnung(founding, nextVersion, hasWebsite),
            }, Rationale: rationale), owner, cancellationToken).ConfigureAwait(false);
            foreach (var previous in valid)
                await ledger.UpdateAsync(new CompanyUpdateRequest(previous.Id, Status: "ersetzt", Rationale: "Ersetzt durch " + created.Value.Id,
                    AddLinks: [new CompanyLinkTarget("ersetzt", created.Value.Id)]), owner, cancellationToken).ConfigureAwait(false);
            changed.Add("Geschäftsordnung v" + nextVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        NotifyChanged(ledger.CompanyId);
        return changed;
    }

    /// <summary>The owner decides a large initiative during its objection period: release it at once or object (it is discarded).</summary>
    public async Task DecideObjectionAsync(SqliteCompanyLedger ledger, string initiativeId, bool release, string? reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var initiative = await ledger.GetAsync(initiativeId, cancellationToken).ConfigureAwait(false)
            ?? throw new CompanyValidationException($"Vorhaben {initiativeId} gibt es nicht.");
        if (initiative.Kind != CompanyKinds.Vorhaben || initiative.Status != "einspruchsfrist")
            throw new CompanyValidationException($"{initiativeId} ist nicht in der Einspruchsfrist.");
        await ledger.UpdateAsync(new CompanyUpdateRequest(initiativeId, Status: release ? "aktiv" : "verworfen",
            Rationale: string.IsNullOrWhiteSpace(reason) ? (release ? "Vom Inhaber vor Fristende freigegeben" : "Einspruch des Inhabers") : reason.Trim()),
            CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        NotifyChanged(ledger.CompanyId);
    }

    /// <summary>
    /// The owner's approval list of projects per mode. A website that is no longer an approved Codex project is
    /// cleared, so the publication pipeline never works outside the approvals.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetProjectBindingsAsync(SqliteCompanyLedger ledger, IReadOnlyList<CompanyProjectBinding> bindings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var changes = await CompanyProjects.SetBindingsAsync(ledger, bindings, SelfImprovementTool.Repository, cancellationToken).ConfigureAwait(false);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        if (firm?.Text("webseite") is { } website && !(await CompanyProjects.BoundAsync(ledger, cancellationToken).ConfigureAwait(false))
                .Any(project => project.Text("modus") == "codex" && string.Equals(project.Text("pfad"), website, StringComparison.OrdinalIgnoreCase)))
        {
            await ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Data: new JsonObject { ["webseite"] = null }, Rationale: "Webseiten-Projekt ist nicht mehr freigegeben"),
                CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
            changes = [.. changes, "Webseite zurückgesetzt"];
        }
        if (changes.Count > 0) NotifyChanged(ledger.CompanyId);
        return changes;
    }
}

/// <summary>The operating settings of a company: the founding choices plus the limits of the operation.</summary>
public sealed record CompanySettings(
    string Name,
    string Purpose,
    string? Author,
    string LegalStatus,
    string? ContentLicense,
    string? CodeLicense,
    int Autonomy,
    string? Website,
    int MaxOwnInitiatives,
    int MaxModulesPerView,
    int PublicationsPerWeek,
    int DeadMansDays);
