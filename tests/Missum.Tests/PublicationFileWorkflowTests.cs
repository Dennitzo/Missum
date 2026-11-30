using System.Text;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Core.Research;

namespace Missum.Tests;

public sealed class PublicationFileWorkflowTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task ExistingNestedPublicationRemainsTheAuthoritativeFile()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        const string projectId = "research-file-workflow";
        var root = Path.Combine(environment.Directory, "Science", projectId);
        var existing = Path.Combine(root, "publications", "existing-owner", "current", "Publikation.md");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        const string authored = "# Bestehende Untersuchung\n\n## Berechnung\n\n$F=ma$ bleibt erhalten.\n";
        await File.WriteAllTextAsync(existing, authored);
        using var service = Service(environment);

        var path = await service.EnsureWorkspaceDocumentAsync(projectId, environment.Directory, "Neuer UI-Titel");
        await PdfAsync(path, CancellationToken.None);
        var publication = await service.EnsureCurrentAsync(projectId);

        Assert.Equal(existing, path);
        Assert.NotNull(publication);
        Assert.Equal(existing, publication.MarkdownPath);
        Assert.Equal(authored, await File.ReadAllTextAsync(existing));
        Assert.False(File.Exists(Path.Combine(environment.Directory, "Publikation.md")));
        Assert.False(File.Exists(Path.Combine(root, "Publikation.md")));
    }

    [Fact]
    public async Task UserProjectRootWinsOverAnExistingLegacyTree()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        const string projectId = "research-root-wins";
        var legacy = Path.Combine(environment.Directory, "Science", projectId);
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(Path.Combine(legacy, "Publikation.md"), "# Veraltete Kopie\n\nAlter Text.");
        var source = Path.Combine(environment.Directory, "Publikation.md");
        await File.WriteAllTextAsync(source, "# Aktueller Projektstand\n\nAktueller Text.");
        using var service = Service(environment);
        Assert.Equal(source, await service.EnsureWorkspaceDocumentAsync(projectId, environment.Directory));
        await PdfAsync(source, CancellationToken.None);
        Assert.Equal(source, (await service.EnsureCurrentAsync(projectId))!.MarkdownPath);
    }

    [Fact]
    public async Task NewProjectNeedsNoResearchRowsAndKeepsOneEditableDocument()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        using var service = Service(environment);
        var source = await service.EnsureWorkspaceDocumentAsync("research-new-file", environment.Directory, "Offene Frage");
        Assert.Equal(Path.Combine(environment.Directory, "Publikation.md"), source);
        Assert.Equal("# Offene Frage\n\n## Literatur und Daten\n\n### Fachliteratur\n\n### Forschungsdaten\n\n",
            await File.ReadAllTextAsync(source));
        Assert.Null(await environment.Get<IScientificResearchRepository>().GetProjectAsync("research-new-file"));

        await File.WriteAllTextAsync(source, "# Offene Frage\n\n## Ansatz\n\nDie Annahme wird untersucht.");
        Assert.Null(await service.EnsureCurrentAsync("research-new-file"));
        await PdfAsync(source, CancellationToken.None);
        var publication = await service.EnsureCurrentAsync("research-new-file");
        Assert.NotNull(publication);
        Assert.Equal(Path.ChangeExtension(source, ".pdf"), publication.PdfPath);
        Assert.Equal(0, publication.Revision);
        Assert.Empty(Directory.EnumerateDirectories(environment.Directory, ".missum-publication-*"));
        Assert.False(Directory.Exists(Path.Combine(environment.Directory, "publications")));
        Assert.False(Directory.Exists(Path.Combine(environment.Directory, "Science")));
    }

    [Fact]
    public async Task EditingAndRemovingSectionsCannotBeOverwrittenByOldDatabaseState()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var session = await environment.Get<IChatRepository>().CreateSessionAsync("Publikation", ChatMode.Coding);
        const string projectId = "research-edited-file";
        var now = DateTimeOffset.UtcNow;
        var project = new ScientificResearchProject(projectId, session.Id, "mathematicalInvestigation", "Alt", "Alt",
            "codingWorkspaceResearch", "multiPath", "active", 1, 83, now, now, environment.Directory);
        await environment.Get<IScientificResearchRepository>().UpsertProjectAsync(project);
        using var service = Service(environment);
        var source = await service.EnsureWorkspaceDocumentAsync(projectId, environment.Directory);
        await File.WriteAllTextAsync(source, "# Aktuelle Publikation\n\n## Entfernt\n\nALTERABSCHNITT\n\n## Behalten\n\nNeuer Befund.");
        await PdfAsync(source, CancellationToken.None);
        var first = (await service.EnsureCurrentAsync(projectId))!;
        const string edited = "# Aktuelle Publikation\n\n## Behalten\n\nNur dieser Befund bleibt.";
        await File.WriteAllTextAsync(source, edited);

        var updated = (await service.EnsureCurrentAsync(projectId))!;
        Assert.Equal(first.PdfPath, updated.PdfPath);
        Assert.Equal(edited, await File.ReadAllTextAsync(source));
        Assert.DoesNotContain("ALTERABSCHNITT", await File.ReadAllTextAsync(source));
        Assert.Equal(project, await environment.Get<IScientificResearchRepository>().GetProjectAsync(projectId));
        File.Delete(source);
        Assert.Null(await service.EnsureCurrentAsync(projectId));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task ReferencedPlotIsStagedByContentHashWithoutEditingManuscript()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        using var service = Service(environment);
        var source = await service.EnsureWorkspaceDocumentAsync("research-plot-file", environment.Directory, "Messdaten");
        var work = Path.Combine(environment.Directory, "work");
        Directory.CreateDirectory(work);
        var plot = Path.Combine(work, "plot.png");
        await File.WriteAllBytesAsync(plot, Png);
        const string manuscript = "# Messdaten\n\n## Ergebnis\n\n![Gleichungsvergleich](work/plot.png)\n\nDie Kurven vergleichen dieselben Gleichungen.";
        await File.WriteAllTextAsync(source, manuscript);

        var first = await ScientificPublicationImages.PrepareDocumentAsync(manuscript, environment.Directory, environment.Directory);
        await File.WriteAllBytesAsync(plot, ChangedPng());
        var updated = await ScientificPublicationImages.PrepareDocumentAsync(manuscript, environment.Directory, environment.Directory);

        Assert.Matches(@"!\[Gleichungsvergleich\]\(figures/[a-f0-9]{64}\.png\)", first.Markdown);
        Assert.Matches(@"!\[Gleichungsvergleich\]\(figures/[a-f0-9]{64}\.png\)", updated.Markdown);
        Assert.NotEqual(Assert.Single(first.Images).Sha256, Assert.Single(updated.Images).Sha256);
        Assert.Equal(manuscript, await File.ReadAllTextAsync(source));
    }

    [Fact]
    public void LeanSyntaxIsNotPresentedAsMathematicalProseAndExistingExplanationIsPreserved()
    {
        const string source = "# Beweis\n\n## Aussage\n\nDie Summe ist wegen der Kommutativität unverändert.\n\n"
            + "```lean\ntheorem swap (a b : Nat) : a + b = b + a := by omega\n```\n\n"
            + "## Grenzen\n\nDies bestätigt keine physikalische Modellannahme.";
        var prose = ScientificPublicationService.PreparePublicationProse(source);
        Assert.Contains("Die Summe ist wegen der Kommutativität unverändert.", prose);
        Assert.Contains("als mathematischer Beweis mit Voraussetzungen", prose);
        Assert.Contains("## Grenzen", prose);
        Assert.Contains("Dies bestätigt keine physikalische Modellannahme.", prose);
        Assert.DoesNotContain("```", prose);
        Assert.DoesNotContain("theorem swap", prose);
        Assert.DoesNotContain("by omega", prose);
        Assert.DoesNotContain("vollständig geprüft", prose);
    }

    [Theory]
    [InlineData("```lean4\ntheorem swap : True := by trivial\n```")]
    [InlineData("~~~~LEAN\ntheorem swap : True := by trivial\n~~~~")]
    [InlineData("```lean\ntheorem swap : True := by trivial")]
    public void LeanFenceVariantsDoNotLeakUntranslatedMachineProofs(string fence)
    {
        var prose = ScientificPublicationService.PreparePublicationProse("# Beweis\n\n" + fence);
        Assert.Contains("Redaktioneller Hinweis", prose);
        Assert.DoesNotContain("theorem swap", prose);
        Assert.DoesNotContain("by trivial", prose);
        Assert.DoesNotContain("vollständig geprüft", prose);
    }

    [Fact]
    public void OrdinaryCodeAndMathematicalProofTextRemainUnchanged()
    {
        const string source = "# Beweis\n\nSei $x\\in\\mathbb{R}$. Aus $2x=(1+1)x=x+x$ folgt die Behauptung.\n\n"
            + "```python\nlean = 'a project tool'\nprint(lean)\n```";
        var prose = ScientificPublicationService.PreparePublicationProse(source);
        Assert.Contains(source, prose.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("Redaktioneller Hinweis", prose);
    }

    [Fact]
    public async Task ProjectIdentifierCannotEscapeIntoAnotherFolder()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        using var service = Service(environment);
        Assert.Throws<ArgumentException>(() => service.RegisterWorkspace("../other", environment.Directory));
    }

    private static ScientificPublicationService Service(TestEnvironment environment) =>
        new(environment.Get<IScientificResearchRepository>(), Path.Combine(environment.Directory, "fallback"));

    // Stands in for the PDF the AI builds with science.buildPublication; the service only reads it.
    private static async Task<string> PdfAsync(string source, CancellationToken token)
    {
        var pdf = Path.ChangeExtension(source, ".pdf");
        await File.WriteAllTextAsync(pdf, "%PDF-1.7\n" + new string(' ', 1200), new UTF8Encoding(false), token);
        return pdf;
    }

    private static byte[] ChangedPng()
    {
        var data = "Plot\0changed"u8.ToArray();
        var chunk = new byte[data.Length + 12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        uint crc = uint.MaxValue;
        foreach (var value in chunk.AsSpan(4, data.Length + 4))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0u);
        }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), ~crc);
        return [.. Png[..^12], .. chunk, .. Png[^12..]];
    }
}
