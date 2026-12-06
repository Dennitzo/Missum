using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Core.Models;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_MANAGEMENT=deleted-sessions: runs on a copy of real data (Missum.db and company record) in an
/// isolated profile. Checks that sessions the owner deleted are no problem for „Betrieb starten“: orders of deleted
/// sessions are withdrawn (not handed to the management), deleted project and planning sessions come back, stale
/// bindings resolve to nothing, „Anhalten“ cancels deleted sessions without error, the start is idempotent and the
/// cockpit renders. No AI run is started. Writes native-management-deleted-validation.json.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task VerifyManagementDeletedSessionsSmokeAsync()
    {
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1640, 1000));
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?> { ["checks"] = checks };
        var chats = App.Current.GetService<Missum.Core.Contracts.IChatRepository>();
        try
        {
            var company = Companies.Directory.List().Single();
            report["company"] = company.Id;
            var ledger = await Companies.OpenAsync(company.Id);
            async Task<bool> Exists(Guid id) => await chats.GetSessionAsync(id) is not null;

            // State before the start: orders and sessions that point to deleted sessions.
            var orphanOrders = new List<string>();
            foreach (var order in await CompanyService.OwnerOrdersInProgressAsync(ledger))
                if (!await Exists(Guid.Parse(order.Text("sitzung")!))) orphanOrders.Add(order.Id);
            var deletedSessions = new HashSet<Guid>();
            foreach (var task in await ledger.ListAsync(CompanyKinds.Aufgabe, includeArchived: true))
                if (Guid.TryParse(task.Text("sitzung"), out var id) && !await Exists(id)) deletedSessions.Add(id);
            var areas = (await CompanyProjects.BoundAsync(ledger, CancellationToken.None))
                .Where(area => !area.Archived && area.Text("modus") is { } mode && !CompanyProjects.IsReadOnlyMode(mode) && Directory.Exists(area.Text("pfad"))).ToList();
            var deletedProjectSessions = 0;
            foreach (var area in areas)
                if (Guid.TryParse(await ledger.ReadMetaAsync("sitzung:projekt:" + area.Id), out var id) && !await Exists(id)) { deletedProjectSessions++; deletedSessions.Add(id); }
            report["before"] = new { orphanOrders, deletedSessions = deletedSessions.Count, deletedProjectSessions };
            checks["scenarioHasDeletedSessions"] = deletedSessions.Count > 0 || orphanOrders.Count > 0;

            // Stale bindings of deleted sessions resolve to nothing instead of failing.
            var resolved = 0;
            foreach (var id in deletedSessions) if (await Companies.ResolveSessionAsync(id) is not null) resolved++;
            checks["deletedSessionsResolveToNothing"] = resolved == 0;

            // „Anhalten“ cancels every company session, deleted ones included, without error.
            Exception? stopFailure = null;
            try { await CompanyOperations.StopAsync(company.Id, CancellationToken.None); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { stopFailure = exception; }
            report["stopFailure"] = stopFailure?.ToString();
            checks["stopWithDeletedSessions"] = stopFailure is null;

            // The start steps of „Betrieb starten“ before any AI run.
            var first = await CompanyOperations.PrepareStartAsync(company.Id);
            report["firstStart"] = new { first.DroppedOrders, first.CreatedProjectSessions, first.PlanningSession };
            checks["ordersOfDeletedSessionsWithdrawn"] = orphanOrders.All(id => first.DroppedOrders.Contains(id))
                && (await Task.WhenAll(orphanOrders.Select(id => ledger.GetAsync(id)))).All(order => order?.Status == "verworfen");
            checks["noWithdrawnOrderIsOpenWork"] = (await ledger.ListAsync(CompanyKinds.Weisung, status: "offen")).All(item => !orphanOrders.Contains(item.Id));
            var remaining = 0;
            foreach (var order in await CompanyService.OwnerOrdersInProgressAsync(ledger))
                if (!await Exists(Guid.Parse(order.Text("sitzung")!))) remaining++;
            checks["noOrderPointsToADeletedSession"] = remaining == 0;

            // Every approved project has its one company session again, in its mode and folder, bound to the project.
            var projectSessionsOk = true;
            foreach (var area in areas)
            {
                var ok = Guid.TryParse(await ledger.ReadMetaAsync("sitzung:projekt:" + area.Id), out var id)
                    && await chats.GetSessionAsync(id) is { } session
                    && session.ChatMode == CompanyProjects.ChatModeOf(area.Text("modus")!)
                    && string.Equals(session.CodingWorkspacePath, area.Text("pfad"), StringComparison.OrdinalIgnoreCase)
                    && await ledger.SessionBindingAsync(id.ToString("D")) is { Role: CompanyOperationsService.ProjectSessionRole } binding && binding.AreaId == area.Id;
                projectSessionsOk &= ok;
            }
            checks["projectSessionsPresent"] = projectSessionsOk && first.CreatedProjectSessions == deletedProjectSessions;
            checks["planningSessionPresent"] = first.PlanningSession is { } planning && await chats.GetSessionAsync(planning) is { ChatMode: ChatMode.Management };

            // A second start finds nothing left to repair.
            var second = await CompanyOperations.PrepareStartAsync(company.Id);
            report["secondStart"] = new { second.DroppedOrders, second.CreatedProjectSessions, second.PlanningSession };
            checks["startIsIdempotent"] = second.DroppedOrders.Count == 0 && second.CreatedProjectSessions == 0 && second.PlanningSession == first.PlanningSession;
            checks["chainIntact"] = (await ledger.VerifyChainAsync()).Intact;

            // The cockpit opens on the planning session and renders its views.
            await NavigateAsync("session.open", new { sessionId = first.PlanningSession });
            await WaitForLongAsync(() => IsManagementMode && _mgmtLedger?.CompanyId == company.Id, 30, "Cockpit der kopierten Firma erschien nicht");
            if (_mgmtViews.Count > 0)
            {
                SelectManagementView(_mgmtViews[0].Id);
                await WaitForLongAsync(() => _mgmtView == _mgmtViews[0].Id && !Descendants(_mgmtBody!).OfType<ContentControl>().Any(control => control.Content is ProgressRing), 30, "Erste Ansicht wurde nicht gefüllt");
            }
            checks["cockpitRenders"] = !Descendants(_mgmtBody!).OfType<TextBlock>().Any(text => text.Text.StartsWith("Nicht darstellbar", StringComparison.Ordinal));
            await Task.Delay(700);
            report["cockpit"] = await CaptureWindowAsync("management-deleted-1-cockpit.png");
            SelectManagementView(ManagementJournalView);
            await WaitForLongAsync(() => _mgmtView == ManagementJournalView && _mgmtJournalList is not null, 30, "Journal erschien nicht");
            checks["journalShowsWithdrawal"] = orphanOrders.Count == 0
                || Descendants(_mgmtJournalList!).OfType<TextBlock>().Any(text => text.Text.Contains("vom Inhaber gelöscht", StringComparison.Ordinal));
            await Task.Delay(500);
            report["journal"] = await CaptureWindowAsync("management-deleted-2-journal.png");
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-management-deleted-validation.json"), JsonSerializer.Serialize(report, ManagementSmokeJson));
        }
        if (checks.Any(pair => pair.Value is false))
            throw new InvalidOperationException("Gelöschte Sitzungen: check failed: " + JsonSerializer.Serialize(checks));
    }
}
