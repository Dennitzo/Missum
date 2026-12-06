using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>Operation state of one company as the cockpit shows it.</summary>
public sealed record CompanyOperationState(string CompanyId, string Status, string? CurrentTask, string? Detail, DateTimeOffset? Since, int TasksToday);

/// <summary>
/// Continuous operation of the mode „Unternehmensführung“ (plan section 9): after the owner starts it, each
/// company works through its record in a fixed order – directives, repairs, upkeep, replacing fictional legacy
/// content, expansion – one run at a time. The owner always has priority; every task has limits; three failed
/// attempts pause a task; repeated failures or a long silence of the owner put the company into upkeep mode.
/// Operation survives app restarts (state in the company record) and is stopped by „Anhalten“ (an older record may still say „notbremse“, which counts as stopped).
/// </summary>
public sealed class CompanyOperationsService(
    CompanyService companies,
    CompanySitePipeline site,
    CompanyModelClient model,
    MissumAiAssistantService assistant,
    IChatRepository chats,
    ILogger<CompanyOperationsService> logger) : IAsyncDisposable
{
    public static readonly TimeSpan OwnerQuietPeriod = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan TaskTimeLimit = TimeSpan.FromMinutes(90);
    public static readonly TimeSpan PlanningTimeLimit = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MinimumPlanningInterval = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MaximumPlanningInterval = TimeSpan.FromHours(4);
    private const int MaximumAttempts = 3;
    private const int MaximumConsecutiveFailures = 5;

    private readonly ConcurrentDictionary<string, Worker> _workers = new(StringComparer.Ordinal);
    private long _ownerActiveTicks = DateTimeOffset.MinValue.UtcTicks;

    public event Action<string>? Changed;

    /// <summary>
    /// The UI's live channel, set by the coordinator when a page is ready: company runs stream messages, tool
    /// steps, status and context exactly like the owner's runs, so their sessions show live and the context
    /// indicator is current. Without a page the runs work unchanged.
    /// </summary>
    public Func<MissumAiAssistantUpdate, Task>? LiveUpdates { get; set; }

    /// <summary>Sends a fresh state snapshot (running state, sidebar) to the UI when a company run starts or ends.</summary>
    public Func<Task>? RunsChanged { get; set; }

    /// <summary>Cancels every run and queued prompt of the given sessions (set by the host; the coordinator owns the queue).</summary>
    public Func<IReadOnlyCollection<Guid>, Task>? CancelSessions { get; set; }

    private async Task ForwardAsync(MissumAiAssistantUpdate update)
    {
        if (LiveUpdates is not { } live) return;
        try { await live(update).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A closed or reloading page must never break the company's run.
            CompanyLog.Failed(logger, "Live-Anzeige des Firmenlaufs", exception);
        }
    }

    private async Task NotifyRunsChangedAsync()
    {
        if (RunsChanged is not { } changed) return;
        try { await changed().ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CompanyLog.Failed(logger, "Zustand an die Oberfläche", exception);
        }
    }

    private sealed class Worker(string companyId, FileStream lease)
    {
        public string CompanyId { get; } = companyId;
        public CancellationTokenSource Loop { get; } = new();
        /// <summary>Exclusive lock file of the company record: one Missum instance runs a company at a time.</summary>
        public FileStream Lease { get; } = lease;
        /// <summary>Session of the company run in flight; stopping it cancels the run on the gateway, not only the stream.</summary>
        public Guid? CurrentSession { get; set; }
        public DateTimeOffset NextAttempt { get; set; } = DateTimeOffset.MinValue;
        public Task? Task { get; set; }
        public string Status { get; set; } = "laeuft";
        public string? CurrentTask { get; set; }
        public string? Detail { get; set; }
        public DateTimeOffset Since { get; } = DateTimeOffset.Now;
        public int TasksToday { get; set; }
        public string Day { get; set; } = string.Empty;
        public int ConsecutiveFailures { get; set; }
        public TimeSpan PlanningInterval { get; set; } = MinimumPlanningInterval;
        public DateTimeOffset LastPlanning { get; set; } = DateTimeOffset.MinValue;
        public long LastPlanningSeq { get; set; }
        public bool Yielded { get; set; }
        /// <summary>The gateway rejected the management profile: the AI stack predates this Missum version.</summary>
        public bool GatewayOutdated { get; set; }
    }

    /// <summary>
    /// An outdated AI stack is no failure of the company: no attempt is used up, the owner gets one finding with
    /// the remedy, and the company checks again in 30 minutes (it continues by itself after the update).
    /// </summary>
    private static async Task<bool> HandleOutdatedGatewayAsync(SqliteCompanyLedger ledger, Worker worker, CancellationToken cancellationToken)
    {
        if (!worker.GatewayOutdated) return false;
        worker.GatewayOutdated = false;
        worker.NextAttempt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);
        await CompanySitePipeline.RecordFindingAsync(ledger, null, "ki-stack",
            "Der lokale KI-Stack kennt den Modus Unternehmen noch nicht (Profil management-v1). Bitte den KI-Stack aktualisieren (windows/update-ai-stack.ps1 oder Missum-Installer); die Firma prüft alle 30 Minuten erneut und arbeitet danach von selbst weiter.",
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    // ── Control ────────────────────────────────────────────────────────

    public CompanyOperationState State(string companyId)
    {
        if (_workers.TryGetValue(companyId, out var worker))
            return new CompanyOperationState(companyId, worker.Status, worker.CurrentTask, worker.Detail, worker.Since, worker.TasksToday);
        return new CompanyOperationState(companyId, "angehalten", null, null, null, 0);
    }

    public bool IsRunning(string companyId) => _workers.ContainsKey(companyId);

    /// <summary>Resumes every company whose record says it was running when the app closed.</summary>
    public async Task ResumeAllAsync(CancellationToken cancellationToken)
    {
        foreach (var company in companies.Directory.List())
        {
            try
            {
                var ledger = await companies.OpenAsync(company.Id, cancellationToken).ConfigureAwait(false);
                var status = await ledger.ReadMetaAsync("betrieb", cancellationToken).ConfigureAwait(false);
                if (status is "laeuft" or "pflege") _ = StartWorker(ledger);
            }
            catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or CompanyValidationException)
            {
                CompanyLog.Failed(logger, "Fortsetzen von " + company.Id, exception);
            }
        }
    }

    public async Task StartAsync(string companyId, CancellationToken cancellationToken)
    {
        var ledger = await companies.OpenAsync(companyId, cancellationToken).ConfigureAwait(false);
        var previous = await ledger.ReadMetaAsync("betrieb", cancellationToken).ConfigureAwait(false) ?? "angehalten";
        // The state is written first: the worker's loop stops as soon as it reads „angehalten“.
        await ledger.WriteMetaAsync("betrieb", "laeuft", CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        if (!StartWorker(ledger))
        {
            await ledger.WriteMetaAsync("betrieb", previous, CompanyActor.Host("Betrieb"), CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("Diese Firma wird bereits von einer anderen Missum-Instanz betrieben. Halte sie dort an oder schließe die andere Instanz.");
        }
        Notify(companyId);
    }

    /// <summary>
    /// „Anhalten“ stops everything of the company, reliably:
    /// 1. the state is written first, so the loop and every start check see it;
    /// 2. the worker loop is cancelled and its run is cancelled until it has really ended (also one that was just starting);
    /// 3. all company sessions (task runs, project sessions, the owner's Weisung and work orders, queued prompts)
    ///    are cancelled – before and again after the loop ended, so nothing slips through in between;
    /// 4. whatever happens in between, running tasks are reopened and open runs are closed in the record.
    /// </summary>
    public async Task StopAsync(string companyId, CancellationToken cancellationToken)
    {
        var ledger = await companies.OpenAsync(companyId, cancellationToken).ConfigureAwait(false);
        await ledger.WriteMetaAsync("betrieb", "angehalten", CompanyActor.Owner, cancellationToken).ConfigureAwait(false);
        try
        {
            _workers.TryRemove(companyId, out var worker);
            if (worker is not null)
            {
                await worker.Loop.CancelAsync().ConfigureAwait(false);
                await CancelRunAsync(worker).ConfigureAwait(false);
            }
            await CancelCompanySessionsAsync(ledger).ConfigureAwait(false);
            if (worker?.Task is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false); }
                catch (TimeoutException exception)
                {
                    // A hanging loop must not keep the company locked: release its lease so it can be started again.
                    CompanyLog.Failed(logger, "Ende der Betriebsschleife beim Anhalten", exception);
                    await worker.Lease.DisposeAsync().ConfigureAwait(false);
                }
            }
            await CancelCompanySessionsAsync(ledger).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CompanyLog.Failed(logger, "Anhalten von " + companyId, exception);
        }
        finally
        {
            await ReopenRunningTasksAsync(ledger, "Betrieb angehalten", CancellationToken.None).ConfigureAwait(false);
            await CompanyBookkeeping.CloseStaleRunsAsync(ledger, CancellationToken.None).ConfigureAwait(false);
            Notify(companyId);
            await NotifyRunsChangedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Cancels runs and queued prompts of every session of the company (bounded wait, failures logged).</summary>
    private async Task CancelCompanySessionsAsync(SqliteCompanyLedger ledger)
    {
        if (CancelSessions is not { } cancel) return;
        try { await cancel(await CompanySessionsAsync(ledger, CancellationToken.None).ConfigureAwait(false)).WaitAsync(TimeSpan.FromSeconds(45)).ConfigureAwait(false); }
        catch (TimeoutException exception) { CompanyLog.Failed(logger, "Abbruch der Firmensitzungen", exception); }
    }

    /// <summary>The owner is working in Missum: stop the company's run at once and wait two quiet minutes before continuing.</summary>
    public async Task YieldForOwnerAsync()
    {
        NoteOwnerActivity();
        foreach (var worker in _workers.Values.Where(static worker => worker.CurrentSession is not null).ToList())
        {
            worker.Yielded = true;
            await CancelRunAsync(worker).ConfigureAwait(false);
        }
    }

    /// <summary>Called when the owner submits and again when the owner's run ends; the quiet period counts from the later.</summary>
    public void NoteOwnerActivity() => Interlocked.Exchange(ref _ownerActiveTicks, DateTimeOffset.UtcNow.UtcTicks);

    private bool OwnerQuiet => DateTimeOffset.UtcNow - new DateTimeOffset(Interlocked.Read(ref _ownerActiveTicks), TimeSpan.Zero) > OwnerQuietPeriod;

    /// <summary>Every session of the company: its management-mode sessions, the planning session and all task sessions.</summary>
    private async Task<IReadOnlyCollection<Guid>> CompanySessionsAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        var sessions = new HashSet<Guid>();
        var home = companies.Directory.List().FirstOrDefault(item => item.Id == ledger.CompanyId)?.Headquarters;
        foreach (var session in await chats.ListSessionsAsync(ChatMode.Management, cancellationToken: cancellationToken).ConfigureAwait(false))
            if (home is not null && string.Equals(CompanyDirectory.Normalize(session.CodingWorkspacePath ?? string.Empty), CompanyDirectory.Normalize(home), StringComparison.OrdinalIgnoreCase))
                sessions.Add(session.Id);
        if (Guid.TryParse(await ledger.ReadMetaAsync("sitzung:planung", cancellationToken).ConfigureAwait(false), out var planning)) sessions.Add(planning);
        foreach (var task in await ledger.ListAsync(CompanyKinds.Aufgabe, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            if (Guid.TryParse(task.Text("sitzung"), out var taskSession)) sessions.Add(taskSession);
        foreach (var area in await ledger.ListAsync(CompanyKinds.Bereich, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false))
            if (Guid.TryParse(await ledger.ReadMetaAsync(ProjectSessionKey(area.Id), cancellationToken).ConfigureAwait(false), out var projectSession)) sessions.Add(projectSession);
        return sessions;
    }

    /// <summary>Explicit cancellation: the gateway run ends too, so it can neither keep the model busy nor be reattached later.</summary>
    private async Task CancelRunAsync(Worker worker)
    {
        if (worker.CurrentSession is not { } session) return;
        try { await assistant.CancelCurrentAndWaitAsync(session, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
        catch (TimeoutException exception) { CompanyLog.Failed(logger, "Abbruch des Firmenlaufs", exception); }
    }

    private bool StartWorker(SqliteCompanyLedger ledger)
    {
        if (_workers.ContainsKey(ledger.CompanyId)) return true;
        FileStream lease;
        try
        {
            lease = new FileStream(Path.Combine(ledger.DirectoryPath, "betrieb.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            // Another Missum instance (portable and development build, say) already runs this company.
            CompanyLog.Failed(logger, "Betrieb von " + ledger.CompanyId + " läuft bereits in einer anderen Missum-Instanz", exception);
            return false;
        }
        var worker = new Worker(ledger.CompanyId, lease);
        if (!_workers.TryAdd(ledger.CompanyId, worker)) { lease.Dispose(); return true; }
        worker.Task = Task.Run(() => LoopAsync(ledger, worker));
        return true;
    }

    private static TimeSpan Backoff(int failures) => TimeSpan.FromMinutes(Math.Min(30, Math.Pow(2, Math.Max(0, failures - 1))));

    private void Notify(string companyId)
    {
        Changed?.Invoke(companyId);
        companies.NotifyChanged(companyId);
    }

    private void Report(Worker worker, string status, string? task = null, string? detail = null)
    {
        worker.Status = status;
        worker.CurrentTask = task;
        worker.Detail = detail;
        Notify(worker.CompanyId);
    }

    // ── Loop ───────────────────────────────────────────────────────────

    private async Task LoopAsync(SqliteCompanyLedger ledger, Worker worker)
    {
        var token = worker.Loop.Token;
        try
        {
            await PrepareStartAsync(ledger, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or CompanyValidationException)
        {
            CompanyLog.Failed(logger, "Aufräumen beim Start von " + ledger.CompanyId, exception);
        }
        while (!token.IsCancellationRequested)
        {
            try
            {
                await MaintenanceAsync(ledger, worker, token).ConfigureAwait(false);
                var mode = await ledger.ReadMetaAsync("betrieb", token).ConfigureAwait(false);
                if (mode is "angehalten" or "notbremse") break;
                if (!OwnerQuiet || assistant.ActiveSessionId is not null)
                {
                    Report(worker, "wartet", detail: "Pausiert, solange du in Missum arbeitest.");
                    await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                    continue;
                }
                if (DateTimeOffset.UtcNow < worker.NextAttempt)
                {
                    // After a failed run: wait instead of burning the attempts of every task within minutes.
                    Report(worker, "wartet", detail: "Nach einem fehlgeschlagenen Lauf geht es um " + worker.NextAttempt.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture) + " weiter.");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((worker.NextAttempt - DateTimeOffset.UtcNow).TotalSeconds, 1, 60)), token).ConfigureAwait(false);
                    continue;
                }
                // The owner's own orders come first: an order interrupted by „Anhalten“ or a restart continues in its session.
                if (await ResumeOwnerOrderAsync(ledger, worker, token).ConfigureAwait(false)) continue;
                if (await site.ProcessNextAsync(ledger, token).ConfigureAwait(false) is { } published)
                {
                    Report(worker, "laeuft", detail: published);
                    continue;
                }
                var work = await NextWorkAsync(ledger, worker, mode == "pflege", token).ConfigureAwait(false);
                switch (work)
                {
                    case Planning planning:
                        await RunPlanningAsync(ledger, worker, planning, token).ConfigureAwait(false);
                        break;
                    case TaskWork task:
                        await RunTaskAsync(ledger, worker, task.Task, token).ConfigureAwait(false);
                        break;
                    default:
                        Report(worker, mode == "pflege" ? "pflege" : "bereit", detail: "Nichts Sinnvolles offen; Pflegerhythmus.");
                        await Task.Delay(TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
                        break;
                }
                if (worker.ConsecutiveFailures >= MaximumConsecutiveFailures)
                {
                    await ledger.WriteMetaAsync("betrieb", "pflege", CompanyActor.Host("Betrieb"), token).ConfigureAwait(false);
                    await CompanySitePipeline.RecordFindingAsync(ledger, null, "betrieb",
                        $"{worker.ConsecutiveFailures} Aufgaben in Folge ohne Ergebnis. Die Firma ist im Pflegebetrieb, bis der Inhaber sie neu startet.", token).ConfigureAwait(false);
                    worker.ConsecutiveFailures = 0;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                CompanyLog.Failed(logger, "Betriebsschleife " + ledger.CompanyId, exception);
                Report(worker, "fehler", detail: exception.Message);
                try { await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        _workers.TryRemove(new KeyValuePair<string, Worker>(ledger.CompanyId, worker));
        await worker.Lease.DisposeAsync().ConfigureAwait(false);
        Notify(ledger.CompanyId);
    }

    /// <summary>What the start of operation repaired before any AI work.</summary>
    public sealed record StartPreparation(IReadOnlyList<string> DroppedOrders, int CreatedProjectSessions, Guid? PlanningSession);

    /// <summary>The start steps of „Betrieb starten“ before any AI work, for a company by its id.</summary>
    public async Task<StartPreparation> PrepareStartAsync(string companyId, CancellationToken cancellationToken = default) =>
        await PrepareStartAsync(await companies.OpenAsync(companyId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Everything „Betrieb starten“ settles before the first AI run, so sessions the owner deleted are no problem:
    /// tasks and runs left in flight are reopened and closed, orders whose session was deleted are withdrawn, each
    /// approved project gets its company session back (new if deleted) and the planning session exists. Idempotent.
    /// </summary>
    private async Task<StartPreparation> PrepareStartAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        // Whatever was in flight when Missum closed or crashed is open again; no worker means nothing runs.
        await ReopenRunningTasksAsync(ledger, "Betrieb fortgesetzt; der vorige Lauf endete ohne Abschluss", cancellationToken).ConfigureAwait(false);
        await CompanyBookkeeping.CloseStaleRunsAsync(ledger, cancellationToken).ConfigureAwait(false);
        var dropped = await CompanyService.DropOrdersOfDeletedSessionsAsync(ledger,
            async session => await chats.GetSessionAsync(session, cancellationToken).ConfigureAwait(false) is not null, cancellationToken).ConfigureAwait(false);
        var created = await EnsureProjectSessionsAsync(ledger, cancellationToken).ConfigureAwait(false);
        var home = companies.Directory.List().FirstOrDefault(item => item.Id == ledger.CompanyId)?.Headquarters;
        Guid? planning = home is null || !Directory.Exists(home) ? null : await PlanningSessionAsync(ledger, home, cancellationToken).ConfigureAwait(false);
        if (dropped.Count > 0 || created > 0) Notify(ledger.CompanyId);
        return new StartPreparation(dropped, created, planning);
    }

    private abstract record Work;
    private sealed record Planning(string Prompt, string Reason, IReadOnlyList<string>? Directives = null) : Work;
    private sealed record TaskWork(CompanyObject Task) : Work;

    /// <summary>The owner (or the objection period) answered a request: a reason to plan again.</summary>
    private static bool IsAnswer(CompanyJournalEntry entry) => entry.Kind == CompanyKinds.Anfrage
        && entry.Operation is "status:angenommen" or "status:abgelehnt" or "status:beantwortet" or "status:fristablauf_angenommen";

    private static async Task<Work?> NextWorkAsync(SqliteCompanyLedger ledger, Worker worker, bool upkeepOnly, CancellationToken cancellationToken)
    {
        var directives = (await ledger.ListAsync(CompanyKinds.Weisung, status: "offen", cancellationToken: cancellationToken).ConfigureAwait(false)).ToList();
        if (directives.Count > 0)
        {
            // Planned once per directive: a successful planning run moves it to „in_arbeit“; the briefing keeps it binding.
            var text = string.Join("\n", directives.Select(static item => $"- {item.Id}: {item.Text("text")}"));
            return new Planning($"Neue Weisung(en) des Inhabers:\n{text}\n\nPlane die Umsetzung: halte nötige Entscheidungen fest und lege Aufgaben mit bereich (freigegebenes Projekt), Rolle, Rang 1 und weisung=<ID> an. Braucht eine Weisung keine Aufgabe, halte das mit company.decide (bezug=<ID>) fest.", "Weisung",
                directives.Select(static item => item.Id).ToList());
        }
        var journal = await ledger.JournalAsync(worker.LastPlanningSeq, 2000, cancellationToken: cancellationToken).ConfigureAwait(false);
        var answered = journal.Where(IsAnswer).Select(static entry => entry.ObjectId).Distinct().ToList();
        var findings = journal.Where(static entry => entry.Kind == CompanyKinds.Befund && entry.Operation == "anlegen").Select(static entry => entry.ObjectId).Distinct().ToList();
        if (!upkeepOnly && worker.LastPlanningSeq > 0 && (answered.Count > 0 || findings.Count > 0))
        {
            var lines = new StringBuilder();
            foreach (var id in answered) if (id is not null && await ledger.GetAsync(id, cancellationToken).ConfigureAwait(false) is { } request)
                lines.Append("- ").Append(request.Id).Append(' ').Append(request.Title).Append(" → ").Append(request.Status).Append(request.Text("antwort") is { } answer ? ": " + answer : string.Empty).Append('\n');
            foreach (var id in findings) if (id is not null && await ledger.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Status: "offen" } finding)
                lines.Append("- Befund ").Append(finding.Id).Append(": ").Append(finding.Text("beschreibung")).Append('\n');
            if (lines.Length > 0)
                return new Planning("Seit dem letzten Planungslauf ist Folgendes geschehen:\n" + lines + "\nWerte es aus und plane die nächsten Schritte (Reparaturen zuerst).", "Antwort/Befund");
        }
        var tasks = (await ledger.ListAsync(CompanyKinds.Aufgabe, status: "offen", cancellationToken: cancellationToken).ConfigureAwait(false))
            .OrderBy(static item => item.Number("rang") ?? 5).ThenBy(static item => item.CreatedSeq).ToList();
        // Autonomy level 0: only tasks the owner released run (the request lies in the inbox).
        var advisory = ((await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false))?.Number("autonomiestufe") ?? 1) < 1;
        foreach (var task in tasks)
        {
            if (upkeepOnly && (task.Number("rang") ?? 5) > 3) continue;
            if (advisory && !task.Flag("freigegeben")) continue;
            if ((task.Number("versuche") ?? 0) >= MaximumAttempts)
            {
                await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "blockiert", Rationale: $"{MaximumAttempts} Versuche ohne Abschluss; Strang pausiert"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
                await CompanySitePipeline.RecordFindingAsync(ledger, task.Id, "versuche", $"{task.Id} „{task.Title}“ blieb {MaximumAttempts}-mal ohne Ergebnis und ist blockiert.", cancellationToken).ConfigureAwait(false);
                continue;
            }
            return new TaskWork(task);
        }
        if (upkeepOnly) return null;
        var views = await ledger.ListAsync(CompanyKinds.Ansicht, cancellationToken: cancellationToken).ConfigureAwait(false);
        var intervalPassed = DateTimeOffset.UtcNow - worker.LastPlanning >= worker.PlanningInterval;
        if (worker.LastPlanning == DateTimeOffset.MinValue || (views.Count == 0 && intervalPassed))
        {
            return new Planning(views.Count == 0
                ? "Gründungslauf: Die Firma hat noch kein Cockpit. Verschaffe dir mit dem Lagebild und company.projects einen Überblick über Zweck, freigegebene Projekte und vorhandenen Bestand, schlage bei Bedarf Sparten vor (company.ask), richte mit company.layout ein kleines Cockpit ein und lege die ersten sinnvollen Aufgaben an. Hat die Firma eine Webseite ohne Inventur in der Akte, ist eine Inventur des Bestands eine sinnvolle erste Aufgabe."
                : "Betrieb gestartet. Prüfe die Lage und plane die nächsten Schritte nach der Rangfolge.", "Start");
        }
        if (intervalPassed)
        {
            return new Planning("Kein offener Auftrag. Prüfe die Lage und plane den nächsten sinnvollen Schritt nach der Rangfolge (Pflege, Ersatz von fiktivem Altbestand falls vorhanden, Ausbau von Sparten, Produkten und Experimenten, Erfindungen) im Sinne des Firmenzwecks. Wenn nichts Sinnvolles ansteht, sag das und lege nichts an.", "Eigene Agenda");
        }
        return null;
    }

    // ── Planning runs of the management ────────────────────────────────

    private async Task RunPlanningAsync(SqliteCompanyLedger ledger, Worker worker, Planning planning, CancellationToken cancellationToken)
    {
        var descriptor = companies.Directory.List().First(item => item.Id == ledger.CompanyId);
        // Projects the company created itself (autonomy 2) get their company session before the next planning.
        await EnsureProjectSessionsAsync(ledger, cancellationToken).ConfigureAwait(false);
        var sessionId = await PlanningSessionAsync(ledger, descriptor.Headquarters, cancellationToken).ConfigureAwait(false);
        await CompactPlanningContextAsync(worker, sessionId).ConfigureAwait(false);
        var newest = await ledger.JournalAsync(0, 1, newestFirst: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var before = newest.Count > 0 ? newest[0].Seq : 0;
        Report(worker, "laeuft", "Planung", planning.Reason);
        var ok = await SendAsync(worker, sessionId, planning.Prompt, PlanningTimeLimit, "management", cancellationToken).ConfigureAwait(false) is { Status: MessageStatus.Completed };
        var after = await ledger.JournalAsync(before, 5000, cancellationToken: cancellationToken).ConfigureAwait(false);
        var productive = after.Any(static entry => entry.ActorClass == CompanyActorClass.Model);
        worker.LastPlanning = DateTimeOffset.UtcNow;
        if (worker.Yielded)
        {
            // Paused for the owner: the same triggers (answers, findings, directives) come up again afterwards.
            worker.Yielded = false;
            return;
        }
        if (await HandleOutdatedGatewayAsync(ledger, worker, cancellationToken).ConfigureAwait(false)) return;
        if (!ok)
        {
            worker.ConsecutiveFailures++;
            worker.NextAttempt = DateTimeOffset.UtcNow + Backoff(worker.ConsecutiveFailures);
            return;
        }
        worker.ConsecutiveFailures = 0;
        // The planning saw the state at its start: an answer of the owner that arrived meanwhile stays a trigger
        // for the next planning instead of being skipped with the run's own entries.
        var missed = after.FirstOrDefault(IsAnswer);
        worker.LastPlanningSeq = missed is not null ? missed.Seq - 1 : after.Count > 0 ? after[^1].Seq : before;
        // Nothing new decided or planned: wait longer next time instead of producing activity for its own sake.
        worker.PlanningInterval = productive ? MinimumPlanningInterval
            : TimeSpan.FromTicks(Math.Min(MaximumPlanningInterval.Ticks, worker.PlanningInterval.Ticks * 2));
        await SettleDirectivesAsync(ledger, planning.Directives, before, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// After a completed planning run each planned directive is either in work (tasks reference it), done
    /// (a decision references it and no task does) or marked as planned, so it is not planned again and again.
    /// </summary>
    private static async Task SettleDirectivesAsync(SqliteCompanyLedger ledger, IReadOnlyList<string>? directives, long since, CancellationToken cancellationToken)
    {
        if (directives is not { Count: > 0 }) return;
        var host = CompanyActor.Host("Betrieb");
        var tasks = await ledger.ListAsync(CompanyKinds.Aufgabe, cancellationToken: cancellationToken).ConfigureAwait(false);
        var decisions = (await ledger.ListAsync(CompanyKinds.Entscheidung, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(item => item.CreatedSeq > since).ToList();
        foreach (var id in directives)
        {
            if (await ledger.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { Status: "offen" } directive) continue;
            var decided = new List<CompanyObject>();
            foreach (var decision in decisions)
                if ((await ledger.LinksAsync(decision.Id, cancellationToken).ConfigureAwait(false)).Any(link => link.FromId == decision.Id && link.ToId == id)) decided.Add(decision);
            var hasTasks = tasks.Any(item => item.Text("weisung") == id);
            if (!hasTasks && decided.Count > 0)
                await ledger.UpdateAsync(new CompanyUpdateRequest(id, Status: "erledigt", Rationale: "Ohne Aufgaben umgesetzt: " + string.Join(", ", decided.Select(static item => item.Id))), host, cancellationToken).ConfigureAwait(false);
            else
                await ledger.UpdateAsync(new CompanyUpdateRequest(id, Status: "in_arbeit", Rationale: hasTasks ? "Aufgaben angelegt" : "Geplant; die Geschäftsführung führt die Weisung im Lagebild weiter"), host, cancellationToken).ConfigureAwait(false);
        }
    }

    // ── Task runs in the company's Codex/Science sessions ──────────────

    /// <summary>
    /// One task: Missum runs it in the one company session „Firma · Projekt“ of the approved project (every task of
    /// the project uses the same session), prompts it like the owner would in that mode, and books run, answer and –
    /// where the owner allows it – a commit. While the task runs, the session is bound to it (company.task reports it
    /// done); afterwards it is bound to the project again. Codex and Science runs report back with company.task; a
    /// ChatGPT run's answer is its result.
    /// </summary>
    private async Task RunTaskAsync(SqliteCompanyLedger ledger, Worker worker, CompanyObject task, CancellationToken cancellationToken)
    {
        // Set as soon as the session is bound to the task, so it is bound back even when the run throws.
        var bound = new System.Runtime.CompilerServices.StrongBox<Guid>(Guid.Empty);
        try
        {
            await RunTaskInProjectSessionAsync(ledger, worker, task, bound, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The project's session belongs to the project again: an owner prompt there is a work order of the project.
            if (bound.Value != Guid.Empty && task.Text("bereich") is { } areaId)
            {
                await ledger.BindSessionAsync(bound.Value.ToString("D"), areaId, areaId, ProjectSessionRole, CancellationToken.None).ConfigureAwait(false);
                companies.ForgetSession(bound.Value);
            }
        }
    }

    private async Task RunTaskInProjectSessionAsync(SqliteCompanyLedger ledger, Worker worker, CompanyObject task, System.Runtime.CompilerServices.StrongBox<Guid> bound, CancellationToken cancellationToken)
    {
        var host = CompanyActor.Host("Betrieb");
        var area = task.Text("bereich") is { } areaId ? await ledger.GetAsync(areaId, cancellationToken).ConfigureAwait(false) : null;
        var path = area?.Text("pfad");
        var projectMode = area?.Text("modus");
        if (area is null || area.Archived || path is null || !Directory.Exists(path) || projectMode is null || CompanyProjects.IsReadOnlyMode(projectMode))
        {
            var reason = area is null || area.Archived ? "kein freigegebenes Projekt" : projectMode is not null && CompanyProjects.IsReadOnlyMode(projectMode)
                ? "ein Meetings-Projekt (nur lesbar)" : "ein Projekt ohne vorhandenen Ordner";
            await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "blockiert", Rationale: "Die Aufgabe nennt " + reason), host, cancellationToken).ConfigureAwait(false);
            await CompanySitePipeline.RecordFindingAsync(ledger, task.Id, "projekt", $"{task.Id} „{task.Title}“ nennt {reason}. Die Geschäftsführung muss ein freigegebenes Projekt zuweisen.", cancellationToken).ConfigureAwait(false);
            return;
        }
        var mode = CompanyProjects.ChatModeOf(projectMode);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        var initiative = task.Text("vorhaben") is { } initiativeId ? await ledger.GetAsync(initiativeId, cancellationToken).ConfigureAwait(false) : null;
        var sessionId = await ProjectSessionAsync(ledger, area, mode, cancellationToken).ConfigureAwait(false);
        await ledger.BindSessionAsync(sessionId.ToString("D"), task.Id, area.Id, task.Text("rolle") ?? "Ausführung", cancellationToken).ConfigureAwait(false);
        bound.Value = sessionId;
        companies.ForgetSession(sessionId);
        await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "laeuft", Data: new JsonObject
        {
            ["versuche"] = (long)(task.Number("versuche") ?? 0) + 1, ["sitzung"] = sessionId.ToString("D"),
        }, Rationale: "Missum startet die Aufgabe in " + CompanyProjects.ModeTitle(projectMode) + " · " + area.Title), host, cancellationToken).ConfigureAwait(false);
        Report(worker, "laeuft", task.Id + " · " + task.Title, area.Title);

        // Commits only where the owner allows them, and never over uncommitted work of the owner.
        var mayCommit = area.Flag("commit") && area.Text("rechte") == "voll";
        var ownerChanges = mayCommit && await CompanySitePipeline.IsDirtyAsync(path, cancellationToken).ConfigureAwait(false);
        var prompt = await BriefAsync(ledger, task, area, firm, initiative, cancellationToken).ConfigureAwait(false);
        // All tasks of the project share this session: a long history is compacted before the next task.
        await CompactSessionContextAsync(worker, sessionId, task.Id + " · " + task.Title, "Kontext der Projektsitzung wird komprimiert").ConfigureAwait(false);
        ChatMessage? answer = null;
        try
        {
            answer = await SendAsync(worker, sessionId, prompt, TaskTimeLimit, projectMode, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Cancelled by shutdown or Anhalten: the task must not stay „läuft“ without a run.
            if (cancellationToken.IsCancellationRequested && await ledger.GetAsync(task.Id, CancellationToken.None).ConfigureAwait(false) is { Status: "laeuft" })
                await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "offen", Data: new JsonObject { ["versuche"] = (long)(task.Number("versuche") ?? 0) },
                    Rationale: "Betrieb unterbrochen; wird fortgesetzt"), host, CancellationToken.None).ConfigureAwait(false);
        }
        var ok = answer is { Status: MessageStatus.Completed };
        if (worker.GatewayOutdated)
        {
            worker.Yielded = true;
            await HandleOutdatedGatewayAsync(ledger, worker, cancellationToken).ConfigureAwait(false);
        }
        if (worker.Yielded)
        {
            worker.Yielded = false;
            if (await ledger.GetAsync(task.Id, cancellationToken).ConfigureAwait(false) is { Status: "laeuft" })
                await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "offen", Data: new JsonObject { ["versuche"] = (long)(task.Number("versuche") ?? 0) },
                    Rationale: "Für den Inhaber pausiert; wird fortgesetzt"), host, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        // The answer of the run is evidence of what the session did, in every mode.
        string? answerEvidence = null;
        if (ok && !string.IsNullOrWhiteSpace(answer!.Content))
        {
            var stored = await ledger.StoreEvidenceAsync(System.Text.Encoding.UTF8.GetBytes(answer.Content), "antwort", sessionId.ToString("D"), cancellationToken).ConfigureAwait(false);
            answerEvidence = (await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Beleg, "Antwort zu " + task.Id, new JsonObject
            {
                ["art"] = "antwort", ["hash"] = stored.Hash, ["pfad"] = Path.GetRelativePath(ledger.DirectoryPath, stored.StoredPath), ["herkunft"] = "Sitzung " + sessionId.ToString("D"),
            }, Links: [new CompanyLinkTarget("beleg_fuer", task.Id)], IdempotencyKey: "antwort:" + answer.Id.ToString("D")), host, cancellationToken).ConfigureAwait(false)).Value.Id;
        }
        // ChatGPT has no company tools: its answer is the result of the research task.
        if (ok && projectMode == "chatgpt" && await ledger.GetAsync(task.Id, cancellationToken).ConfigureAwait(false) is { Status: "laeuft" })
        {
            await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "erledigt", Data: new JsonObject
            {
                ["ergebnis"] = CompanyToolExecutor.Shorten(answer!.Content, 5900),
            }, Rationale: "Antwort der ChatGPT-Sitzung", Evidence: answerEvidence is null ? null : [answerEvidence]), host, cancellationToken).ConfigureAwait(false);
        }
        var after = await ledger.GetAsync(task.Id, cancellationToken).ConfigureAwait(false);
        if (after?.Status == "erledigt")
        {
            worker.ConsecutiveFailures = 0;
            worker.TasksToday++;
            if (mayCommit && ownerChanges)
            {
                await CompanySitePipeline.RecordFindingAsync(ledger, area.Id, "commit",
                    $"Im Projekt {area.Title} lagen vor der Aufgabe nicht committete Änderungen. Missum hat die Ergebnisse der Firma deshalb nicht committet; bitte die Änderungen sichten und selbst committen.", cancellationToken).ConfigureAwait(false);
            }
            else if (mayCommit)
            {
                var chain = await ledger.VerifyChainAsync(cancellationToken).ConfigureAwait(false);
                var commit = await CompanySitePipeline.CommitAsync(path, $"{task.Id}: {task.Title}", [("Missum-Aufgabe", task.Id), ("Missum-Journal", chain.Intact ? chain.Head : "unterbrochen")],
                    cancellationToken, firm?.Text("autor")).ConfigureAwait(false);
                if (commit is not null)
                {
                    await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Beleg, "Commit " + commit[..Math.Min(7, commit.Length)], new JsonObject
                    {
                        ["art"] = "commit", ["hash"] = commit, ["herkunft"] = path,
                    }, Links: [new CompanyLinkTarget("beleg_fuer", task.Id)], IdempotencyKey: "commit:" + commit), host, cancellationToken).ConfigureAwait(false);
                }
            }
            if (task.Text("weisung") is { } directive && await ledger.GetAsync(directive, cancellationToken).ConfigureAwait(false) is { Status: "in_arbeit" or "offen" })
            {
                var remaining = (await ledger.ListAsync(CompanyKinds.Aufgabe, cancellationToken: cancellationToken).ConfigureAwait(false))
                    .Count(item => item.Text("weisung") == directive && item.Status is "offen" or "laeuft" or "blockiert");
                if (remaining == 0)
                    await ledger.UpdateAsync(new CompanyUpdateRequest(directive, Status: "erledigt", Rationale: "Alle Aufgaben der Weisung erledigt"), host, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            if (!ok || after?.Status is "laeuft" or "offen")
            {
                worker.ConsecutiveFailures++;
                if (!ok) worker.NextAttempt = DateTimeOffset.UtcNow + Backoff(worker.ConsecutiveFailures);
            }
            if (after?.Status == "laeuft")
                await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "offen", Rationale: ok ? "Lauf endete ohne Abschlussmeldung" : "Lauf abgebrochen oder fehlgeschlagen"),
                    host, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The one company session „Firma · Projekt“ of an approved project, created if it is missing. Every task of
    /// the project runs there; sessions of the owner are never used.
    /// </summary>
    private async Task<Guid> ProjectSessionAsync(SqliteCompanyLedger ledger, CompanyObject area, ChatMode mode, CancellationToken cancellationToken)
    {
        async Task<Guid?> ExistingAsync() =>
            Guid.TryParse(await ledger.ReadMetaAsync(ProjectSessionKey(area.Id), cancellationToken).ConfigureAwait(false), out var id)
            && await chats.GetSessionAsync(id, cancellationToken).ConfigureAwait(false) is { } session && session.ChatMode == mode ? id : null;
        if (await ExistingAsync().ConfigureAwait(false) is { } existing) return existing;
        await EnsureProjectSessionsAsync(ledger, cancellationToken).ConfigureAwait(false);
        return await ExistingAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Die Firmensitzung des Projekts {area.Title} ließ sich nicht anlegen.");
    }

    private static async Task<string> BriefAsync(SqliteCompanyLedger ledger, CompanyObject task, CompanyObject area, CompanyObject? firm, CompanyObject? initiative, CancellationToken cancellationToken)
    {
        var mode = area.Text("modus") ?? "codex";
        var text = new StringBuilder();
        text.Append("Auftrag der Firma ").Append(firm?.Title).Append(" (").Append(task.Id).Append("): ").Append(task.Title).Append('\n');
        // Every task of the project runs in this one session: earlier tasks above are history, this one is the order now.
        text.Append("Neue Aufgabe in der Firmensitzung dieses Projekts. Frühere Aufträge im Verlauf sind eigene Aufgaben mit eigenem Abschluss; bearbeite jetzt nur diese.\n");
        text.Append("Autor aller Inhalte: ").Append(firm?.Text("autor"));
        if (firm?.Text("lizenz_inhalte") is { } contentLicence) text.Append(" · Lizenz der Inhalte: ").Append(contentLicence);
        if (firm?.Text("lizenz_code") is { } codeLicence) text.Append(" · Lizenz des Codes: ").Append(codeLicence);
        text.Append('\n');
        if (mode != "chatgpt")
        {
            text.Append("Rolle: ").Append(task.Text("rolle") ?? "Ausführung").Append('\n');
            text.Append("Projekt: ").Append(area.Title).Append(" (").Append(area.Text("pfad")).Append(", Rechte ").Append(area.Text("rechte"))
                .Append(area.Flag("commit") ? ", Missum committet Ergebnisse" : ", ohne Commits").Append(")\n");
            // The run may read every approved project (the policy allows it); naming them avoids guessing paths.
            var readable = (await CompanyProjects.BoundAsync(ledger, cancellationToken).ConfigureAwait(false))
                .Where(item => item.Id != area.Id && item.Text("pfad") is { Length: > 0 }).ToList();
            if (readable.Count > 0)
                text.Append("Weitere freigegebene Projekte (nur lesen, etwa für Belege): ")
                    .Append(string.Join("; ", readable.Select(static item => $"{item.Title} ({CompanyProjects.ModeTitle(item.Text("modus") ?? "codex")}, {item.Text("pfad")})"))).Append('\n');
        }
        if (initiative is not null)
            text.Append("Vorhaben: ").Append(initiative.Title).Append(" · Ziel: ").Append(initiative.Text("ziel")).Append(" · Erfolgskriterium: ").Append(initiative.Text("erfolgskriterium")).Append('\n');
        text.Append('\n').Append(task.Text("beschreibung")).Append('\n');
        var acceptance = task.List("akzeptanz");
        if (acceptance.Count > 0) text.Append("\nAkzeptanzkriterien:\n").Append(string.Join("\n", acceptance.Select(static item => "- " + item))).Append('\n');
        if (mode == "chatgpt")
        {
            text.Append("\nRecherchiere gründlich und belege Aussagen mit Quellen. Deine Antwort ist das Ergebnis dieses Auftrags.");
            return text.ToString();
        }
        if (area.Text("rechte") == "lesen") text.Append("\nDas Projekt ist für die Firma nur lesbar: analysieren und berichten, nichts ändern.\n");
        if (CompanyPolicy.IsUnder(area.Text("pfad"), firm?.Text("webseite")))
            text.Append("\nWebseite: Inhalte nach dem Inhaltsmodell der Webseite (README der Webseite) in content/<art>/<slug>/, meta.json immer mit status \"entwurf\". Danach site.build und site.check. Generator (tools/), Vorlagen (templates/), Design und erzeugte HTML-Seiten nie von Hand ändern. Fiktiver Altbestand ist kein Beleg. Veröffentlichen nur über company.publish_request; veröffentlichte Inhalte erst mit ueberarbeiten=true öffnen.\n");
        var trace = await ledger.TraceAsync(task.Id, 6, cancellationToken).ConfigureAwait(false);
        if (trace.Count > 1)
            text.Append("\nHerkunft: ").Append(string.Join(" ← ", trace.Skip(1).Select(static step => step.Value.Id + " " + step.Value.Title))).Append('\n');
        text.Append("\nSchließe mit company.task (aktion=erledigt, ergebnis, offene_punkte, selbsteinschaetzung) ab, oder mit aktion=blockiert und dem Grund.");
        return text.ToString();
    }

    /// <summary>
    /// One company run in the mode of its session: Codex and Science through the coding route (company tools,
    /// workspace), ChatGPT through the research route. Cancelled explicitly on the gateway at its time limit, on
    /// yield, stop and shutdown. Returns the assistant message, or null when the run did not start.
    /// </summary>
    private async Task<ChatMessage?> SendAsync(Worker worker, Guid sessionId, string prompt, TimeSpan limit, string projectMode, CancellationToken cancellationToken)
    {
        if (!OwnerQuiet || assistant.ActiveSessionId is not null)
        {
            // The owner started something in the meantime: give way without counting it as a failure.
            worker.Yielded = true;
            return null;
        }
        worker.CurrentSession = sessionId;
        companies.MarkUnattended(sessionId, true);
        using var timeLimit = new CancellationTokenSource(limit);
        // The run is cancelled until it has really ended, also when the stop arrives while it is still starting.
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onTimeLimit = timeLimit.Token.Register(() => _ = StopUntilEndedAsync(worker, started.Task)).ConfigureAwait(false);
        await using var onStop = cancellationToken.Register(() => _ = StopUntilEndedAsync(worker, started.Task)).ConfigureAwait(false);
        try
        {
            await NotifyRunsChangedAsync().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return null;
            var match = AssistantCoordinator.CreateToolMatch(projectMode == "chatgpt" ? "webSearch" : "coding", prompt);
            var sending = assistant.SendAsync(sessionId, prompt, match, ForwardAsync, CancellationToken.None);
            started.TrySetResult(sending);
            var message = await sending.ConfigureAwait(false);
            if (message.Status == MessageStatus.Failed
                && (message.Content.StartsWith(MissumAiAssistantService.OutdatedGatewayFailure[..60], StringComparison.Ordinal)
                    || message.Content.StartsWith("The local Missum AI server is older", StringComparison.Ordinal)))
                worker.GatewayOutdated = true;
            return timeLimit.IsCancellationRequested && message.Status == MessageStatus.Completed ? message with { Status = MessageStatus.Cancelled } : message;
        }
        catch (InvalidOperationException exception)
        {
            // Another run occupies the single lane (usually the owner): try again later.
            CompanyLog.Failed(logger, "Firmenlauf", exception);
            worker.Yielded = true;
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // Gateway unreachable or a broken session: a failed attempt with backoff, never a task stuck in „läuft“.
            CompanyLog.Failed(logger, "Firmenlauf", exception);
            return null;
        }
        finally
        {
            started.TrySetResult(Task.CompletedTask);
            worker.CurrentSession = null;
            companies.MarkUnattended(sessionId, false);
            await NotifyRunsChangedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Continues the first work order or Weisung the owner gave by prompt in a company session whose run was
    /// interrupted (company stopped, Missum closed): with the session's own „Fortsetzen“, as the owner's run, so its
    /// end settles the order. An order that cannot be continued there goes to the management as an open Weisung with
    /// priority 1. Returns true when it did something.
    /// </summary>
    private async Task<bool> ResumeOwnerOrderAsync(SqliteCompanyLedger ledger, Worker worker, CancellationToken cancellationToken)
    {
        // A deleted session takes its order with it; the company carries on without it.
        if ((await CompanyService.DropOrdersOfDeletedSessionsAsync(ledger,
                async session => await chats.GetSessionAsync(session, cancellationToken).ConfigureAwait(false) is not null, cancellationToken).ConfigureAwait(false)).Count > 0)
            Notify(ledger.CompanyId);
        foreach (var order in await CompanyService.OwnerOrdersInProgressAsync(ledger, cancellationToken).ConfigureAwait(false))
        {
            var sessionId = Guid.Parse(order.Text("sitzung")!);
            var messages = await chats.ListMessagesAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var last = messages.Where(static message => message.Role is ChatRole.User or ChatRole.Assistant).OrderBy(static message => message.CreatedAt).LastOrDefault();
            if (last is { Role: ChatRole.Assistant, Status: MessageStatus.Completed })
            {
                // The run finished while its end could not be booked (restart): a work order is done; a Weisung of the
                // management may still wait for its tasks and is left to them.
                var context = await companies.ResolveSessionAsync(sessionId, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (context is { IsManagement: false })
                {
                    await ledger.UpdateAsync(new CompanyUpdateRequest(order.Id, Status: "erledigt", Rationale: "In der Firmensitzung ausgeführt"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
                    Notify(ledger.CompanyId);
                    return true;
                }
                continue;
            }
            if (last is { Role: ChatRole.Assistant, Status: MessageStatus.Cancelled or MessageStatus.Interrupted or MessageStatus.Failed })
            {
                Report(worker, "laeuft", order.Id + " · " + order.Title, "Dein Auftrag wird in seiner Sitzung fortgesetzt.");
                var (continued, busy) = await ContinueAsync(worker, sessionId, last.Id, order.Id, cancellationToken).ConfigureAwait(false);
                // A busy lane (the owner works) is no reason to hand the order over: it continues later.
                if (continued is not null || busy || cancellationToken.IsCancellationRequested) return true;
            }
            else if (last is { Status: MessageStatus.Streaming or MessageStatus.Pending })
            {
                continue; // Missum reattaches an unfinished run itself at startup.
            }
            // Nothing to continue in the session (or the continuation was refused): the management takes the order with priority.
            await ledger.UpdateAsync(new CompanyUpdateRequest(order.Id, Status: "offen", Data: new JsonObject { ["prioritaet"] = 1 },
                Rationale: "Der Auftrag ließ sich in seiner Sitzung nicht fortsetzen; die Geschäftsführung übernimmt ihn mit Vorrang"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
            Notify(ledger.CompanyId);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Runs the session's „Fortsetzen“ for an owner order as the owner's run (not unattended), with the same stop and
    /// yield handling as the company's runs. Busy: another run holds the single lane, try again later.
    /// </summary>
    private async Task<(ChatMessage? Message, bool Busy)> ContinueAsync(Worker worker, Guid sessionId, Guid messageId, string orderId, CancellationToken cancellationToken)
    {
        if (!OwnerQuiet || assistant.ActiveSessionId is not null) return (null, true);
        worker.CurrentSession = sessionId;
        companies.TrackOwnerOrder(sessionId, orderId);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onStop = cancellationToken.Register(() => _ = StopUntilEndedAsync(worker, started.Task)).ConfigureAwait(false);
        try
        {
            await NotifyRunsChangedAsync().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return (null, true);
            var resuming = assistant.ResumeMessageAsync(sessionId, messageId, ForwardAsync, CancellationToken.None);
            started.TrySetResult(resuming);
            return (await resuming.ConfigureAwait(false), false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException)
        {
            // The lane was taken in the meantime (busy) or the message is not resumable after all (the caller hands
            // the order to the management).
            CompanyLog.Failed(logger, "Fortsetzen von " + orderId, exception);
            return (null, assistant.ActiveSessionId is { } active && active != sessionId);
        }
        finally
        {
            started.TrySetResult(Task.CompletedTask);
            worker.CurrentSession = null;
            await NotifyRunsChangedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Cancels the worker's run repeatedly until it has ended (at most one minute).</summary>
    private async Task StopUntilEndedAsync(Worker worker, Task<Task> started)
    {
        try
        {
            var running = await started.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            var deadline = DateTimeOffset.UtcNow.AddMinutes(1);
            while (!running.IsCompleted && DateTimeOffset.UtcNow < deadline)
            {
                await CancelRunAsync(worker).ConfigureAwait(false);
                await Task.WhenAny(running, Task.Delay(500)).ConfigureAwait(false);
            }
        }
        catch (TimeoutException exception) { CompanyLog.Failed(logger, "Abbruch des Firmenlaufs", exception); }
    }

    /// <summary>
    /// Every approved project (except read-only Meetings) gets one company session „Firma · Projekt“ as soon as it is
    /// approved, so the company is visible in the project from the start. The session is bound to the project; the
    /// owner can look into it and write there like into a task session. Idempotent: an existing session is kept.
    /// </summary>
    public async Task<int> EnsureProjectSessionsAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        var created = 0;
        foreach (var area in await CompanyProjects.BoundAsync(ledger, cancellationToken).ConfigureAwait(false))
        {
            if (area.Archived || area.Text("modus") is not { } mode || CompanyProjects.IsReadOnlyMode(mode)) continue;
            if (area.Text("pfad") is not { } path || !System.IO.Directory.Exists(path)) continue;
            var key = ProjectSessionKey(area.Id);
            if (Guid.TryParse(await ledger.ReadMetaAsync(key, cancellationToken).ConfigureAwait(false), out var existing)
                && await chats.GetSessionAsync(existing, cancellationToken).ConfigureAwait(false) is not null)
                continue;
            var title = $"{firm?.Title ?? "Firma"} · {area.Title}";
            var session = await chats.CreateSessionAsync(title.Length > 160 ? title[..160] : title, CompanyProjects.ChatModeOf(mode), cancellationToken).ConfigureAwait(false);
            await chats.SetCodingWorkspacePathAsync(session.Id, path, cancellationToken).ConfigureAwait(false);
            await ledger.BindSessionAsync(session.Id.ToString("D"), area.Id, area.Id, ProjectSessionRole, cancellationToken).ConfigureAwait(false);
            await ledger.WriteMetaAsync(key, session.Id.ToString("D"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
            companies.ForgetSession(session.Id);
            created++;
        }
        return created;
    }

    /// <summary>Role of the standing company session of an approved project (its binding names the project, not a task).</summary>
    public const string ProjectSessionRole = "Projektsitzung";

    private static string ProjectSessionKey(string areaId) => "sitzung:projekt:" + areaId;

    /// <summary>The management's planning session in the company's own project. Created once, reused afterwards.</summary>
    public const string PlanningSessionTitle = "Geschäftsführung · Betrieb";

    /// <summary>Above this stored context the planning session is compacted before the next planning run.</summary>
    public const int PlanningCompactionTokens = 96_000;

    /// <summary>
    /// The planning session collects every planning run. With a large model window it never compacts on its own, and
    /// each step then re-reads hundreds of thousands of tokens (minutes per step). Compacting it at the same context
    /// size keeps the loaded model untouched and the briefing carries the current state anyway.
    /// </summary>
    private Task CompactPlanningContextAsync(Worker worker, Guid sessionId) =>
        CompactSessionContextAsync(worker, sessionId, "Planung", "Kontext der Geschäftsführung wird komprimiert");

    /// <summary>A company session that is reused (planning, a project's session) is compacted above <see cref="PlanningCompactionTokens"/>.</summary>
    private async Task CompactSessionContextAsync(Worker worker, Guid sessionId, string task, string detail)
    {
        if (assistant.LastContextTokens(sessionId) is not > PlanningCompactionTokens || assistant.IsRunning) return;
        worker.CurrentSession = sessionId;
        companies.MarkUnattended(sessionId, true);
        try
        {
            Report(worker, "laeuft", task, detail);
            await assistant.CompactSessionContextAsync(sessionId, ForwardAsync, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException)
        {
            // The owner took the lane or the gateway is busy: plan with the full context this time.
            CompanyLog.Failed(logger, "Kontextkomprimierung (" + task + ")", exception);
        }
        finally
        {
            worker.CurrentSession = null;
            companies.MarkUnattended(sessionId, false);
        }
    }

    private async Task<Guid> PlanningSessionAsync(SqliteCompanyLedger ledger, string workspace, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(await ledger.ReadMetaAsync("sitzung:planung", cancellationToken).ConfigureAwait(false), out var existing)
            && await chats.GetSessionAsync(existing, cancellationToken).ConfigureAwait(false) is { ChatMode: ChatMode.Management } session)
        {
            // An owner prompt once renamed the planning session; it keeps its fixed name.
            if (session.Title != PlanningSessionTitle) await chats.RenameSessionAsync(existing, PlanningSessionTitle, cancellationToken).ConfigureAwait(false);
            return existing;
        }
        var created = await chats.CreateSessionAsync(PlanningSessionTitle, ChatMode.Management, cancellationToken).ConfigureAwait(false);
        await chats.SetCodingWorkspacePathAsync(created.Id, workspace, cancellationToken).ConfigureAwait(false);
        await ledger.WriteMetaAsync("sitzung:planung", created.Id.ToString("D"), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
        return created.Id;
    }

    private static async Task ReopenRunningTasksAsync(SqliteCompanyLedger ledger, string reason, CancellationToken cancellationToken)
    {
        foreach (var task in await ledger.ListAsync(CompanyKinds.Aufgabe, status: "laeuft", cancellationToken: cancellationToken).ConfigureAwait(false))
            await ledger.UpdateAsync(new CompanyUpdateRequest(task.Id, Status: "offen", Rationale: reason), CompanyActor.Host("Betrieb"), cancellationToken).ConfigureAwait(false);
    }

    // ── Upkeep: deadlines, exports, reports, dead man's switch ─────────

    private async Task MaintenanceAsync(SqliteCompanyLedger ledger, Worker worker, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var host = CompanyActor.Host("Governance");
        // Each step on its own: a locked folder or a failing export must not stop deadlines, tasks or planning.
        await StepAsync(ledger, "fristen", () => DeadlinesAsync(ledger, now, host, cancellationToken), cancellationToken).ConfigureAwait(false);

        var today = DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (worker.Day != today) { worker.Day = today; worker.TasksToday = 0; }
        if (await ledger.ReadMetaAsync("_tagespflege", cancellationToken).ConfigureAwait(false) != today)
        {
            // Marked first: a failing daily step is reported once a day, not on every pass.
            await ledger.WriteMetaAsync("_tagespflege", today, CompanyActor.Host("Pflege"), cancellationToken).ConfigureAwait(false);
            await StepAsync(ledger, "tagespflege", () => DailyAsync(ledger, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        // The briefing needs the site's figures from the start, not only after the first daily upkeep.
        if (await ledger.ReadMetaAsync("_webseitenpruefung", cancellationToken).ConfigureAwait(false) is null
            && await CompanySitePipeline.WebsiteAsync(ledger, cancellationToken).ConfigureAwait(false) is { } site && File.Exists(Path.Combine(site, "tools", "check-site.mjs")))
        {
            await StepAsync(ledger, "webseitenpruefung", async () =>
                await CompanySitePipeline.RememberCheckAsync(ledger, await CompanySitePipeline.CheckFolderAsync(site, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }
        var lastExport = await ledger.ReadMetaAsync("_export_zeit", cancellationToken).ConfigureAwait(false);
        if (!DateTimeOffset.TryParse(lastExport, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exported) || now - exported > TimeSpan.FromMinutes(15))
        {
            await ledger.WriteMetaAsync("_export_zeit", now.ToString("O", CultureInfo.InvariantCulture), CompanyActor.Host("Export"), cancellationToken).ConfigureAwait(false);
            await StepAsync(ledger, "export", () => CompanyExporter.ExportAsync(ledger, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        // Dead man's switch: no word from the owner for too long → upkeep only.
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        var days = firm?.Number("totmann_tage") ?? 30;
        var ownerLast = (await ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"journal","filter":[{"feld":"akteur","op":"ist","wert":"owner"}],"sortierung":"-seq","limit":1}"""), cancellationToken).ConfigureAwait(false))
            .Rows is { Count: > 0 } ownerRows ? ownerRows[0]["zeit"]?.GetValue<string>() : null;
        if (ownerLast is not null && DateTimeOffset.TryParse(ownerLast, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ownerAt)
            && now - ownerAt > TimeSpan.FromDays(days) && await ledger.ReadMetaAsync("betrieb", cancellationToken).ConfigureAwait(false) == "laeuft")
        {
            await ledger.WriteMetaAsync("betrieb", "pflege", host, cancellationToken).ConfigureAwait(false);
            await CompanySitePipeline.RecordFindingAsync(ledger, null, "totmannschalter", $"Seit {days} Tagen keine Reaktion des Inhabers; nur noch Pflegebetrieb.", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StepAsync(SqliteCompanyLedger ledger, string name, Func<Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CompanyLog.Failed(logger, "Pflegeschritt " + name + " von " + ledger.CompanyId, exception);
            try
            {
                await CompanySitePipeline.RecordFindingAsync(ledger, null, name, $"Der Pflegeschritt „{name}“ schlug fehl: {exception.Message}", cancellationToken).ConfigureAwait(false);
            }
            catch (Exception inner) when (inner is IOException or Microsoft.Data.Sqlite.SqliteException or CompanyValidationException)
            {
                CompanyLog.Failed(logger, "Befund zu " + name, inner);
            }
        }
    }

    /// <summary>Objection periods: an unopposed proposal is applied first and only then marked accepted; an invalid one is rejected visibly.</summary>
    private static async Task DeadlinesAsync(SqliteCompanyLedger ledger, DateTimeOffset now, CompanyActor host, CancellationToken cancellationToken)
    {
        foreach (var request in await ledger.ListAsync(CompanyKinds.Anfrage, status: "offen", cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (request.Text("frist") is not { } deadline || !DateTimeOffset.TryParse(deadline, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until) || until > now) continue;
            try
            {
                await CompanyService.ApplyProposalAsync(ledger, request, "Einspruchsfrist abgelaufen", byOwner: false, cancellationToken).ConfigureAwait(false);
                await ledger.UpdateAsync(new CompanyUpdateRequest(request.Id, Status: "fristablauf_angenommen", Rationale: "48 Stunden ohne Einspruch des Inhabers"), host, cancellationToken).ConfigureAwait(false);
            }
            catch (CompanyValidationException exception)
            {
                await ledger.UpdateAsync(new CompanyUpdateRequest(request.Id, Status: "abgelehnt", Rationale: "Der Vorschlag ließ sich nicht anlegen: " + exception.Message), host, cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (var initiative in await ledger.ListAsync(CompanyKinds.Vorhaben, status: "einspruchsfrist", cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            // Without a recorded deadline the period counts from the creation.
            var until = initiative.Text("frist_ende") is { } deadline && DateTimeOffset.TryParse(deadline, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : initiative.CreatedAt.Add(CompanyToolExecutor.ObjectionPeriod);
            if (until <= now)
                await ledger.UpdateAsync(new CompanyUpdateRequest(initiative.Id, Status: "aktiv", Rationale: "Einspruchsfrist ohne Einspruch abgelaufen"), host, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DailyAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(DateTime.Now);
        foreach (var metric in await ledger.ListAsync(CompanyKinds.Kennzahl, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (metric.Data["abfrage"] is not JsonObject query) continue;
            try
            {
                var value = await ledger.QueryAsync(CompanyQuery.Parse(query), cancellationToken).ConfigureAwait(false);
                if (value.Value is { } number) await ledger.RecordMetricValueAsync(metric.Id, day, number, cancellationToken).ConfigureAwait(false);
            }
            catch (CompanyValidationException exception)
            {
                await CompanySitePipeline.RecordFindingAsync(ledger, metric.Id, "kennzahl", exception.Message, cancellationToken).ConfigureAwait(false);
            }
        }
        await CompanyModules.CheckAsync(ledger, day, cancellationToken).ConfigureAwait(false);
        await ledger.BackupAsync(cancellationToken).ConfigureAwait(false);
        var report = await CompanyExporter.DailyProtocolAsync(ledger, day.AddDays(-1), cancellationToken).ConfigureAwait(false);
        if (report is not null)
        {
            await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Bericht, "Tagesprotokoll " + day.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                new JsonObject { ["art"] = "tag", ["zeitraum"] = day.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["text"] = report },
                IdempotencyKey: "tag:" + day.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), CompanyActor.Host("Pflege"), cancellationToken).ConfigureAwait(false);
        }
        // The first upkeep of each ISO week writes the letter, even if Missum was closed on Monday.
        await WeeklyLetterAsync(ledger, day, cancellationToken).ConfigureAwait(false);
        // Website and record must agree: run the deterministic site check once a day.
        if (await CompanySitePipeline.WebsiteAsync(ledger, cancellationToken).ConfigureAwait(false) is { } website && File.Exists(Path.Combine(website, "tools", "check-site.mjs")))
        {
            var check = await CompanySitePipeline.CheckFolderAsync(website, cancellationToken).ConfigureAwait(false);
            await CompanySitePipeline.RememberCheckAsync(ledger, check, cancellationToken).ConfigureAwait(false);
            if (check["erfolgreich"]?.GetValue<bool>() != true)
                await CompanySitePipeline.RecordFindingAsync(ledger, null, "webseite", "Die tägliche Webseitenprüfung meldet Fehler: " + CompanyToolExecutor.Shorten(check.ToJsonString(), 1500), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WeeklyLetterAsync(SqliteCompanyLedger ledger, DateOnly day, CancellationToken cancellationToken)
    {
        var key = "woche:" + ISOWeek.GetYear(day.ToDateTime(TimeOnly.MinValue)).ToString(CultureInfo.InvariantCulture) + "-" + ISOWeek.GetWeekOfYear(day.ToDateTime(TimeOnly.MinValue)).ToString("00", CultureInfo.InvariantCulture);
        if (await ledger.ReadMetaAsync("_wochenbrief", cancellationToken).ConfigureAwait(false) == key) return;
        // The first letter comes after the first full week; a brand-new company has nothing to report yet.
        if (await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false) is { } founded && DateTimeOffset.UtcNow - founded.CreatedAt < TimeSpan.FromDays(7)) return;
        await ledger.WriteMetaAsync("_wochenbrief", key, CompanyActor.Host("Wochenbrief"), cancellationToken).ConfigureAwait(false);
        var briefing = await CompanyBriefing.BuildAsync(ledger, cancellationToken).ConfigureAwait(false);
        var protocol = await CompanyExporter.WeekSummaryAsync(ledger, day, cancellationToken).ConfigureAwait(false);
        string text;
        try
        {
            text = await model.AskAsync($"Schreibe den Wochenbrief der Geschäftsführung an den Inhaber: höchstens eine Seite, sachlich, auf Deutsch, ohne erfundene Zahlen. Gliederung: Was erreicht wurde, was offen ist, was der Inhaber entscheiden soll (mit IDs). Nur diese Daten verwenden:\n\n{briefing}\n\n{protocol}", 5000, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or InvalidDataException)
        {
            text = "Der Wochenbrief konnte nicht vom Modell geschrieben werden (" + exception.Message + "). Grundlage:\n\n" + protocol;
        }
        await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Bericht, "Wochenbrief " + key[6..], new JsonObject
        {
            ["art"] = "woche", ["zeitraum"] = key, ["text"] = text.Length > 19_000 ? text[..19_000] : text,
        }, IdempotencyKey: key), CompanyActor.Host("Wochenbrief"), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        var workers = _workers.Values.ToList();
        foreach (var worker in workers)
        {
            await worker.Loop.CancelAsync().ConfigureAwait(false);
            await CancelRunAsync(worker).ConfigureAwait(false);
        }
        foreach (var worker in workers)
        {
            if (worker.Task is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                catch (TimeoutException) { }
                catch (OperationCanceledException) { }
            }
            worker.Loop.Dispose();
            await worker.Lease.DisposeAsync().ConfigureAwait(false);
        }
        _workers.Clear();
    }
}
