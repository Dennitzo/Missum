using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Provider;
using Windows.Foundation;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// MISSUM_SMOKE_UI_COMPANYSETUP=&lt;folder&gt;: the setup of a new company as a page of the main area. A long goal
    /// must keep the page scrollable at a large and a small window, with the buttons in view and nothing cut off;
    /// „Abbrechen“ brings back the previous view, „Anlegen“ creates the company, and „Unternehmen starten“ keeps
    /// the overview open. Writes company-setup-*.png and native-company-setup-validation.json into the data directory.
    /// </summary>
    private async Task VerifyCompanySetupSmokeAsync(string folder)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Einrichtungs-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("Unternehmen-Einrichtung-Smoke: " + message); }
        async Task UntilAsync(Func<bool> done, string what)
        {
            for (var attempt = 0; attempt < 200 && !done(); attempt++) await Task.Delay(50, _lifetime.Token);
            Require(done(), what);
            LayoutRoot.UpdateLayout();
            await WaitForNativePreviewFrameAsync();
        }
        T Find<T>(string id) where T : FrameworkElement =>
            Descendants(_companySetupHost).OfType<T>().First(element => AutomationProperties.GetAutomationId(element) == id);
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(LayoutRoot).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var report = new Dictionary<string, object?>();

        folder = Directory.CreateDirectory(Path.GetFullPath(folder)).FullName;
        if (App.Current.MainWindow is { } window) { window.AppWindow.Resize(SmokeWindowSize(1440, 920)); window.Activate(); }
        string? error = null;
        if (!await CommandAsync("mode.switch", new { chatMode = CompanyMode }, message => error = message)) Require(false, "Moduswechsel abgelehnt: " + error);
        await UntilAsync(() => IsCompanyMode, "Der Modus wurde nicht geöffnet.");

        // Cancel first: the page replaces the main area and gives it back unchanged.
        var before = BodyGrid.Visibility;
        var cancelled = SetUpCompanyAsync(folder);
        await UntilAsync(() => IsCompanySetupOpen && _companySetupHost.Visibility == Visibility.Visible, "Die Einrichtung wurde nicht angezeigt.");
        Require(BodyGrid.Visibility == Visibility.Collapsed, "Die Einrichtung liegt nicht anstelle des Chatbereichs.");
        ((IInvokeProvider)new ButtonAutomationPeer(Find<Button>("CompanySetupCancel")).GetPattern(PatternInterface.Invoke)).Invoke();
        Require(!await cancelled && BodyGrid.Visibility == before && _companySetupHost.Visibility == Visibility.Collapsed, "„Abbrechen“ stellt die Ansicht nicht wieder her.");

        var setup = SetUpCompanyAsync(folder);
        await UntilAsync(() => IsCompanySetupOpen && _companySetupHost.Visibility == Visibility.Visible, "Die Einrichtung wurde nicht erneut angezeigt.");
        var goal = Find<TextBox>("CompanySetupGoal");
        var name = Find<TextBox>("CompanySetupName");
        var scroll = Find<ScrollViewer>("CompanySetupScroll");
        var create = Find<Button>("CompanySetupCreate");
        name.Text = "Einrichtung Labs";
        goal.Text = string.Join("\r", Enumerable.Range(1, 36).Select(line => $"{line}. Ziel: Das Unternehmen baut eine lokale Webseite, betreut Projekte und dokumentiert jeden Schritt."));
        await UntilAsync(() => scroll.ScrollableHeight > 0, "Die Seite lässt sich mit langem Ziel nicht scrollen.");

        async Task CheckAsync(string picture)
        {
            LayoutRoot.UpdateLayout();
            await WaitForNativePreviewFrameAsync();
            var host = Bounds(_companySetupHost);
            var field = Bounds(goal);
            var button = Bounds(create);
            var entry = new Dictionary<string, object?>
            {
                ["host"] = new[] { host.Width, host.Height }, ["goal"] = new[] { field.Width, field.Height }, ["viewport"] = scroll.ViewportHeight,
                ["scrollable"] = scroll.ScrollableHeight, ["createBottom"] = button.Bottom, ["root"] = LayoutRoot.ActualHeight,
            };
            report[picture] = entry;
            // The whole width of the chat area (minus the page padding and the field's rim), not a dialog's width.
            Require(field.Width >= host.Width - 2 * 28 - 48, $"Das Zielfeld nutzt nicht die Breite des Chatbereichs ({field.Width} von {host.Width}).");
            Require(goal.ActualHeight <= Math.Max(goal.MinHeight, scroll.ActualHeight * 0.6) + 1, "Das Zielfeld ist höher als der sichtbare Bereich.");
            Require(button.Bottom <= LayoutRoot.ActualHeight && button.Top >= host.Top && create.IsEnabled, "„Anlegen“ liegt außerhalb des Fensters.");
            Require(scroll.ScrollableHeight > 0, "Die Seite scrollt nicht.");
            await SaveCompanySmokePictureAsync(picture + "-top.png");
            // Scrolled to the end, the last part of the page (the project list) is fully in view.
            scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
            await UntilAsync(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1, "Die Seite scrollt nicht bis zum Ende.");
            var last = (FrameworkElement)((StackPanel)scroll.Content).Children[^1];
            var lastBounds = last.TransformToVisual(scroll).TransformBounds(new Rect(0, 0, last.ActualWidth, last.ActualHeight));
            report[picture + "-end"] = new[] { lastBounds.Top, lastBounds.Bottom, scroll.ActualHeight, scroll.ViewportHeight };
            Require(lastBounds.Bottom <= scroll.ActualHeight + 1 && lastBounds.Top >= 0, "Das Ende der Seite ist abgeschnitten.");
            await SaveCompanySmokePictureAsync(picture + "-end.png");
            scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        await CheckAsync("company-setup-large");
        if (App.Current.MainWindow is { } small) small.AppWindow.Resize(SmokeWindowSize(980, 620));
        await Task.Delay(400, _lifetime.Token);
        await CheckAsync("company-setup-small");
        if (App.Current.MainWindow is { } large) large.AppWindow.Resize(SmokeWindowSize(1440, 920));
        await Task.Delay(400, _lifetime.Token);

        // „Anlegen“ stores name and goal and creates the project as the folder dialog would.
        ((IInvokeProvider)new ButtonAutomationPeer(create).GetPattern(PatternInterface.Invoke)).Invoke();
        Require(await setup, "„Anlegen“ meldet keinen Erfolg.");
        if (!await CommandAsync("session.projectCreate", new { workspacePath = folder, chatMode = CompanyMode }, message => error = message))
            Require(false, "Projektordner abgelehnt: " + error);
        await UntilAsync(() => _companyWorkspace is not null && _companyState.ValueKind == JsonValueKind.Object, "Das Unternehmen wurde nicht geladen.");
        Require(S(_companyState, "name") == "Einrichtung Labs" && S(_companyState, "goal").Split('\n').Length == 36, "Name oder langes Ziel wurden nicht gespeichert.");
        Require(_activeCompanyView == SessionViewKind.CompanyOverview, "Nach dem Anlegen erscheint nicht die Übersicht.");

        // „Unternehmen starten“ keeps the overview open.
        await StartCompanyAsync(continues: false);
        await Task.Delay(1500, _lifetime.Token);
        report["afterStart"] = _activeCompanyView?.ToString() ?? "chat";
        Require(_activeCompanyView == SessionViewKind.CompanyOverview && _companyHost.Visibility == Visibility.Visible && BodyGrid.Visibility == Visibility.Collapsed,
            "Nach „Unternehmen starten“ wurde die Ansicht gewechselt.");
        await SaveCompanySmokePictureAsync("company-setup-started.png");
        await StopCompanyAsync();

        report["passed"] = true;
        report["liquidGlass"] = App.Current.IsLiquidGlassEnabled;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-company-setup-validation.json"),
            JsonSerializer.Serialize(report), _lifetime.Token);
    }
}
