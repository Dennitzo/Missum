using System.Text.Json;
using Missum.App.Services;

namespace Missum.Tests;

public sealed class PublicationWarningTests
{
    private const string Manuscript = "# T\r\n\r\n## A\r\n\r\nRest * hier\r\n\r\n```\r\n## Kein Kapitel\r\nRest * hier\r\n```\r\n\r\n"
        + "$$\r\n# x\r\n$$\r\n\r\nRest * hier\r\n\r\n## B $x$\r\n\r\n`Rest * hier` Rest * hier\r\n";

    private static readonly int[] ExpectedLines = [5, 16, 20];
    private static readonly int[] FindingHeadings = [1, 1, 2];

    private static int Line(int? index) => Manuscript[..index!.Value].Count(static character => character == '\n') + 1;

    [Fact]
    public void RepeatedLeftoversKeepTheirOwnLinesAndCodeIsSkipped()
    {
        var locator = new PublicationSourceLocator(Manuscript, headingCount: 3);
        Assert.Equal(ExpectedLines, FindingHeadings.Select(heading => Line(locator.Find(heading, "Rest * hier", 5))));
        Assert.Equal("B $x$", locator.Heading(2)!.Value.Title);
        Assert.Equal(18, Line(locator.Heading(2)!.Value.Index));
        Assert.Null(locator.Find(1, "fehlt", 0));
    }

    [Fact]
    public void AChangedSurroundingIsFoundByAShorterUniquePiece()
    {
        const string text = "# T\n\n## A\n\nLink [`datei`](x) hier\n\n### B\n\nWort eins \\cdot zwei\n\nRest * a\nRest * b\n";
        var locator = new PublicationSourceLocator(text, headingCount: 3);
        Assert.Equal(text.IndexOf("\\cdot", StringComparison.Ordinal), locator.Find(2, "anderer Anfang und Wort eins \\cdot zwei", 29));
        Assert.Equal(text.IndexOf('`', StringComparison.Ordinal), locator.Find(1, "geändert davor Link [`datei`](x) hier", 21));
        // Twice in the chapter: better no line than a wrong one.
        Assert.Null(locator.Find(2, "geänderter Rest * ", 16));
    }

    [Fact]
    public void WithAnotherHeadingCountTheWholeManuscriptIsSearched()
    {
        var locator = new PublicationSourceLocator(Manuscript, headingCount: 7);
        Assert.Null(locator.Heading(1));
        Assert.Equal(5, Line(locator.Find(2, "Rest * hier", 5)));
    }

    [Fact]
    public void TheToolResultCarriesTheWarningsOfASuccessfulBuild()
    {
        var project = Directory.CreateTempSubdirectory("missum-publication-warnings-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(project, "publication-build.json"), """
                {"status":"success","exitCode":0,"errors":[],"warnings":[{"kind":"emphasis","section":"A","source":"Rest *",
                "reason":"Stern","sourceLocations":[{"line":5,"endLine":5,"column":6,"offset":20,"length":6}]}]}
                """);
            var (success, result) = SciencePublicationBuildService.ReadReceipt(project, 0, "", 1, checkOnly: false);
            Assert.True(success);
            Assert.Equal(1, result.GetProperty("warningCount").GetInt32());
            Assert.Equal(5, result.GetProperty("warnings")[0].GetProperty("locations")[0].GetProperty("line").GetInt32());
            Assert.Contains("Warnungen", result.GetProperty("next").GetString(), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Array, result.GetProperty("errors").ValueKind);
        }
        finally { Directory.Delete(project, recursive: true); }
    }
}
