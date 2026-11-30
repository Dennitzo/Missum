using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Coding;

namespace Missum.Tests;

public sealed class PublicationSectionPreviewTests
{
    private const string Publication = """
        # Bohmsche Mechanik

        Metadaten

        ## Zusammenfassung

        Kurz.

        ## Modell

        Einleitung zum Modell.

        ### Wellenfunktion

        $$
        \psi = 1
        $$

        ### Führungsgleichung

        Text.

        ```python
        # Kein Kapitel
        ```

        ## Literatur und Daten

        - Quelle
        """;

    [Fact]
    public void ParseNumbersChaptersLikeThePublicationRenderer()
    {
        var sections = PublicationSections.Parse(Publication);
        Assert.Equal(["Zusammenfassung", "Modell", "Wellenfunktion", "Führungsgleichung", "Literatur und Daten"],
            sections.Select(static section => section.Title));
        // Front matter is unnumbered; code comments and formulas are no headings.
        Assert.Equal([null, "1", "1.1", "1.2", "2"], sections.Select(static section => section.Number));
        var model = sections[1];
        Assert.Equal(sections[4].StartLine, model.EndLine);
        Assert.Equal(sections[3].StartLine, sections[2].EndLine);
    }

    [Fact]
    public void AFormulaClosedAtTheEndOfItsLastLineDoesNotHideTheFollowingChapters()
    {
        // "…,$$" closes the block on the formula line itself (as in De-Broglie-Bohm 19.14); the next ### starts a new chapter.
        const string text = "# T\n\n## A\n\n### Eins\n\n$$\nw_3 +\nw_4 \\quad\\text{für alle } c,$$\n\nText.\n\n$$ x = 1 $$\n\n### Zwei\n\n\\[\ny\n\\]\n\n### Drei\n\nEnde.\n";
        var sections = PublicationSections.Parse(text);
        Assert.Equal(["A", "Eins", "Zwei", "Drei"], sections.Select(static section => section.Title));
        var eins = sections[1];
        Assert.Equal(sections[2].StartLine, eins.EndLine);
        Assert.Equal(("1.1", "1.2", "1.3"), (sections[1].Number, sections[2].Number, sections[3].Number));
        var edited = text.Replace("Text.", "Text neu.", StringComparison.Ordinal);
        var changed = Assert.Single(PublicationSections.Changed(text, edited));
        Assert.Equal("Eins", changed.Title);
        var marked = PublicationSections.MarkSection(edited, changed);
        var inner = marked[marked.IndexOf(PublicationSections.StartMarker, StringComparison.Ordinal)..marked.IndexOf(PublicationSections.EndMarker, StringComparison.Ordinal)];
        Assert.DoesNotContain("### Zwei", inner, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEditInASubchapterSelectsOnlyThatSubchapter()
    {
        var edited = Publication.Replace("Text.", "Text mit neuer Herleitung.", StringComparison.Ordinal);
        var changed = Assert.Single(PublicationSections.Changed(Publication, edited));
        Assert.Equal(("Führungsgleichung", "1.2"), (changed.Title, changed.Number));
    }

    [Fact]
    public void AnEditInAChapterIntroductionSelectsTheChapterAndTitleEditsAreIgnored()
    {
        var intro = Publication.Replace("Einleitung zum Modell.", "Neue Einleitung.", StringComparison.Ordinal);
        Assert.Equal("Modell", Assert.Single(PublicationSections.Changed(Publication, intro)).Title);
        var title = Publication.Replace("# Bohmsche Mechanik", "# Bohmsche Mechanik II", StringComparison.Ordinal);
        Assert.Empty(PublicationSections.Changed(Publication, title));
        Assert.Empty(PublicationSections.Changed(Publication, Publication.Replace("\n", "\r\n", StringComparison.Ordinal)));
    }

    [Fact]
    public void ANewChapterAndADeletionAreFound()
    {
        var added = Publication.Replace("## Literatur und Daten", "## Ergebnisse\n\nNeu.\n\n## Literatur und Daten", StringComparison.Ordinal);
        var chapter = Assert.Single(PublicationSections.Changed(Publication, added));
        Assert.Equal(("Ergebnisse", "2"), (chapter.Title, chapter.Number));
        var removed = Publication.Replace("Einleitung zum Modell.\n", string.Empty, StringComparison.Ordinal);
        Assert.Equal("Modell", Assert.Single(PublicationSections.Changed(Publication, removed)).Title);
    }

    [Fact]
    public void ALargeRewriteFallsBackToAtMostThreeChapters()
    {
        var rewritten = string.Join('\n', Publication.Split('\n').Select(static line => line.StartsWith('#') ? line : line + " x"));
        var changed = PublicationSections.Changed(Publication, rewritten);
        Assert.InRange(changed.Count, 1, PublicationSections.MaximumChangedSections);
    }

    [Fact]
    public void MarkSectionWrapsExactlyTheChapterInMarkerParagraphs()
    {
        var section = PublicationSections.Parse(Publication).Single(static item => item.Title == "Wellenfunktion");
        var marked = PublicationSections.MarkSection(Publication, section);
        var start = marked.IndexOf(PublicationSections.StartMarker, StringComparison.Ordinal);
        var end = marked.IndexOf(PublicationSections.EndMarker, StringComparison.Ordinal);
        var inner = marked[(start + PublicationSections.StartMarker.Length)..end];
        Assert.Contains("### Wellenfunktion", inner, StringComparison.Ordinal);
        Assert.Contains("\\psi = 1", inner, StringComparison.Ordinal);
        Assert.DoesNotContain("Führungsgleichung", inner, StringComparison.Ordinal);
        // Only the marker paragraphs are added; the manuscript text is unchanged.
        Assert.Equal(Publication.Split('\n').Length + 6, marked.Split('\n').Length);
    }

    [Theory]
    [InlineData("coding.write", "Publikation.md", true)]
    [InlineData("coding.edit", "./publikation.md", true)]
    [InlineData("coding.edit", "work/Publikation.md", false)]
    [InlineData("coding.read", "Publikation.md", false)]
    public void OnlyEditsOfTheProjectPublicationArePreviewed(string tool, string path, bool previewed)
    {
        var arguments = JsonSerializer.SerializeToElement(new { path });
        var result = PublicationSectionPreviewService.PublicationPath(@"C:\Projekt", tool, arguments);
        Assert.Equal(previewed, result is not null);
        if (previewed) Assert.Equal(Path.Combine(@"C:\Projekt", "Publikation.md"), result);
    }

    [Fact]
    public void CardNamesCarryTheChapterNumberAndASafeTitle()
    {
        Assert.Equal("Kapitel 4.2 – Bohmsche Führung.pdf",
            PublicationSectionPreviewService.FileName(new(0, 1, 3, "Bohmsche Führung", "4.2")));
        Assert.Equal("Publikation – Zusammenfassung.pdf",
            PublicationSectionPreviewService.FileName(new(0, 1, 2, "Zusammenfassung", null)));
        Assert.Equal("Kapitel 1 – Strom j r.pdf",
            PublicationSectionPreviewService.FileName(new(0, 1, 2, "Strom $j/r$", "1")));
    }
}
