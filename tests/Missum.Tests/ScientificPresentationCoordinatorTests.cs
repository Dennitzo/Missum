using System.Text;
using Missum.App.Services;
using Missum.Core.Research;

namespace Missum.Tests;

public sealed class ScientificPresentationCoordinatorTests
{
    [Fact]
    public async Task QueuedRefreshShowsTheRebuiltPdfOfTheSameFile()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        var manuscript = Path.Combine(workspace, "Publikation.md");
        await File.WriteAllTextAsync(manuscript, "# Ergebnis\n\nErster Stand.");
        await WritePdfAsync(manuscript, "Erster Stand");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var publications = new ScientificPublicationService(environment.Get<IScientificResearchRepository>(), workspace);
        using var coordinator = new ScientificPresentationCoordinator(publications);
        coordinator.RegisterWorkspace("project", workspace);

        coordinator.Queue("project");
        await coordinator.WaitForIdleAsync("project", timeout.Token);
        var initial = coordinator.GetSnapshot("project")!.Publication!;
        Assert.Equal(Path.ChangeExtension(manuscript, ".pdf"), initial.PdfPath);

        // The AI rebuilt the edition (science.buildPublication); the view picks up the new PDF on the next refresh.
        await File.WriteAllTextAsync(manuscript, "# Ergebnis\n\nDritter und aktueller Stand.", timeout.Token);
        await WritePdfAsync(manuscript, "Dritter und aktueller Stand");
        coordinator.Queue("project");
        await coordinator.WaitForIdleAsync("project", timeout.Token);
        var latest = coordinator.GetSnapshot("project")!;
        Assert.Null(latest.PublicationError);
        Assert.NotNull(latest.Publication);
        Assert.NotEqual(initial.ContentHash, latest.Publication.ContentHash);
        Assert.Equal(initial.PdfPath, latest.Publication.PdfPath);
        Assert.Contains("Dritter und aktueller Stand", await File.ReadAllTextAsync(latest.Publication.PdfPath, timeout.Token));
        Assert.Empty(Directory.EnumerateDirectories(workspace));
    }

    [Fact]
    public async Task UnchangedPollingRetainsTheSnapshotWithoutNotifyingAgain()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        var manuscript = Path.Combine(workspace, "Publikation.md");
        await File.WriteAllTextAsync(manuscript, "# Ergebnis\n\nDie Rechnung folgt hier.");
        await WritePdfAsync(manuscript, "");
        var notices = 0;
        using var publications = new ScientificPublicationService(environment.Get<IScientificResearchRepository>(), workspace);
        using var coordinator = new ScientificPresentationCoordinator(publications);
        coordinator.SnapshotPublished += (_, _) => Interlocked.Increment(ref notices);
        coordinator.RegisterWorkspace("project", workspace);
        coordinator.Queue("project");
        await coordinator.WaitForIdleAsync("project");
        var initial = coordinator.GetSnapshot("project");
        Assert.NotNull(initial?.Publication);
        for (var index = 0; index < 4; index++)
        {
            coordinator.Queue("project");
            await coordinator.WaitForIdleAsync("project");
            Assert.Same(initial, coordinator.GetSnapshot("project"));
        }
        Assert.Equal(1, notices);
    }

    [Fact]
    public async Task IsBuildingOnlyBetweenExternalBuildStartAndEnd()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "Publikation.md"), "# Ergebnis\n\nText.");
        using var publications = new ScientificPublicationService(environment.Get<IScientificResearchRepository>(), workspace);
        using var coordinator = new ScientificPresentationCoordinator(publications);
        coordinator.RegisterWorkspace("project", workspace);

        Assert.False(coordinator.IsBuilding("project"));
        coordinator.Queue("project");
        Assert.False(coordinator.IsBuilding("project"));
        await coordinator.WaitForIdleAsync("project");

        coordinator.BeginExternalBuild("project");
        Assert.True(coordinator.IsBuilding("project"));
        coordinator.EndExternalBuild("project");
        Assert.False(coordinator.IsBuilding("project"));
        await coordinator.WaitForIdleAsync("project");
        Assert.False(coordinator.IsBuilding("project"));
    }

    // Stands in for the PDF the AI builds with science.buildPublication; the coordinator only shows it.
    private static Task WritePdfAsync(string manuscript, string marker) =>
        File.WriteAllTextAsync(Path.ChangeExtension(manuscript, ".pdf"), "%PDF-1.7\n" + new string(' ', 2048) + marker, Encoding.ASCII);
}
