using System.Text;
using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Coding;
using Microsoft.UI.Xaml;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_PUBLICATIONBUILD=1: the "Publikation" tab shows a built PDF; while a publication build runs, the
/// previous PDF is hidden and the spinner with the build info is shown; afterwards the PDF is visible again.
/// Writes publicationbuild-*.png and native-publicationbuild-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task VerifyPublicationBuildSmokeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Publikationsbau-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?>();
        await NavigateAsync("mode.switch", new { chatMode = "claudescience" });
        await Task.Delay(800);

        // A real PDF in the publication layout.
        var project = Path.Combine(App.Current.DataDirectory, "PublicationBuildSmoke");
        Directory.CreateDirectory(project);
        const string manuscript = "# Smoke-Publikation\n\n## Modell\n\nText mit $a = 1$.\n\n$$\nb = 2\n$$\n";
        var section = PublicationSections.Parse(manuscript).Single();
        var source = Path.Combine(project, "Publikation.md");
        await File.WriteAllTextAsync(source, PublicationSections.MarkSection(manuscript, section), new UTF8Encoding(false));
        var pdf = Path.Combine(project, "Publikation.pdf");
        await App.Current.GetService<DocumentPdfExporter>().RenderPublicationSectionAsync(source, pdf, _lifetime.Token);

        var previousOwner = _session;
        var previousMode = _mode;
        var previousProvider = _sciencePresentationSmokeProvider;
        var owner = Guid.NewGuid();
        var projectId = "publication-build-" + owner.ToString("N");
        var presentation = new ScientificPresentationSnapshot(1,
            new ScientificPublicationArtifact(projectId, 0, source, pdf, false, DateTimeOffset.UtcNow, "build-1"), null);
        try
        {
            _sciencePresentationSmokeProvider = id => id == projectId ? presentation : previousProvider?.Invoke(id);
            _session = owner; _mode = "claudescience";
            var state = ResearchState(owner);
            state.Loaded = state.Available = true;
            state.SelectedProjectId = state.RequestedProjectId = projectId;
            state.Projects = [JsonSerializer.SerializeToElement(new { id = projectId, originalQuestion = "Publikationsbau" })];
            ShowChatView();
            _activeResearchSessionId = owner;
            BodyGrid.Visibility = Visibility.Collapsed;
            ResearchHost.Visibility = Visibility.Visible;
            RenderResearchView();
            try
            {
                await WaitForPublicationSmokeAsync(() => _publicationViews.TryGetValue(owner, out var view) && view.HasCompletedNavigation,
                    "Die gebaute Publikation wurde nicht angezeigt.");
            }
            catch (TimeoutException exception)
            {
                await CaptureWindowAsync("publicationbuild-0-timeout.png");
                var view = _publicationViews.GetValueOrDefault(owner);
                throw new TimeoutException(exception.Message + $" view={view is not null} init={view?.IsInitialized} visible={view?.Visibility} "
                    + $"source={view?.PdfSource} hostContent={ReferenceEquals(ResearchHost.Content, _scienceRoot)} host={ResearchHost.Visibility} "
                    + $"busy={_scienceBusyTitle?.Text} notice={_scienceNotice?.Message} pdf={File.Exists(pdf)}", exception);
            }
            var viewer = _publicationViews[owner];
            await Task.Delay(800);
            checks["pdfShown"] = viewer.Visibility == Visibility.Visible && _scienceBusy?.Visibility != Visibility.Visible;
            report["before"] = await CaptureWindowAsync("publicationbuild-1-pdf.png");

            // science.buildPublication runs: the previous PDF gives way to the build progress.
            _sciencePublicationBuildingSmoke = true;
            RenderResearchView();
            await Task.Delay(400);
            checks["buildHidesOldPdf"] = viewer.Visibility == Visibility.Collapsed;
            checks["buildShowsSpinner"] = _scienceBusy?.Visibility == Visibility.Visible && _scienceBusyRing?.IsActive == true
                && _scienceBusyTitle?.Text == "Publikation wird erstellt …";
            // The overlay follows Missum's palette: accent glow in the middle, background color at the edge.
            checks["buildUsesPalette"] = _scienceBusy?.Background is Microsoft.UI.Xaml.Media.RadialGradientBrush { GradientStops.Count: 2 } busyBrush
                && busyBrush.GradientStops[1].Color.R == (byte)ThemeBrush("MissumWindowBrush", 32).Color.R
                && busyBrush.GradientStops[0].Color != busyBrush.GradientStops[1].Color;
            report["building"] = await CaptureWindowAsync("publicationbuild-2-building.png");

            // The build ended: the (new) PDF is visible again.
            _sciencePublicationBuildingSmoke = false;
            presentation = presentation with { Version = 2, Publication = presentation.Publication! with { ContentHash = "build-2", UpdatedAt = DateTimeOffset.UtcNow } };
            RenderResearchView();
            await WaitForPublicationSmokeAsync(() => viewer.HasCompletedNavigation && viewer.Visibility == Visibility.Visible
                && _scienceBusy?.Visibility != Visibility.Visible, "Nach dem Bau erscheint die PDF nicht wieder.");
            checks["pdfBackAfterBuild"] = true;
            report["after"] = await CaptureWindowAsync("publicationbuild-3-after.png");
        }
        finally
        {
            _sciencePublicationBuildingSmoke = false;
            HideResearchView();
            if (_publicationViews.Remove(owner, out var viewer))
            { await viewer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)); _scienceBody?.Children.Remove(viewer); }
            _researchSessions.Remove(owner);
            _sciencePresentationSmokeProvider = previousProvider;
            _session = previousOwner; _mode = previousMode; _scienceViewSignature = null;
            ShowChatView(); RenderSessionTabs();
        }
        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-publicationbuild-validation.json"),
            JsonSerializer.Serialize(report, Missum.App.Services.Meetings.MeetingJson.Indented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Publikationsbau-Smoke fehlgeschlagen: " + string.Join(", ", failed));
    }
}
