using System.Text;
using Missum.App.Services;
using Missum.Core.Research;

namespace Missum.Tests;

public sealed class ScientificPresentationFeedbackTests
{
    [Fact]
    public async Task PassiveTabObserverCannotInterruptPublicationRendering()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "Publikation.md"), "# Ergebnis\n\nGleichung und Begründung.");
        await File.WriteAllTextAsync(Path.Combine(workspace, "Publikation.pdf"), "%PDF-1.7\n" + new string(' ', 2048), Encoding.ASCII);
        using var publications = new ScientificPublicationService(environment.Get<IScientificResearchRepository>(), workspace);
        using var coordinator = new ScientificPresentationCoordinator(publications);
        coordinator.SnapshotPublished += (_, _) => throw new InvalidOperationException("Closed tab");
        coordinator.RegisterWorkspace("project", workspace);
        coordinator.Queue("project");
        await coordinator.WaitForIdleAsync("project");
        Assert.NotNull(coordinator.GetSnapshot("project")!.Publication);
        Assert.Null(coordinator.GetSnapshot("project")!.PublicationError);
    }
}
