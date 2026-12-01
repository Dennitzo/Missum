using System.Text.Json;
using Missum.Ai.Server.Core.Coding;

namespace Missum.Ai.Server.Tests;

public sealed class ScienceProjectLayoutTests
{
    [Theory]
    [InlineData("Publikation.md")]
    [InlineData("Changes.md")]
    [InlineData("./README.md")]
    [InlineData("inputs/smith2021.pdf")]
    [InlineData("work/phase2_check.py")]
    [InlineData("work\\lean\\Identitaet.lean")]
    [InlineData("artifacts/phase2/result.csv")]
    [InlineData("figures/bahn.png")]
    [InlineData("Figures/bahn.svg")]
    [InlineData(".vscode/settings.json")]
    public void NewFilesInTheSharedLayoutAreAccepted(string path) =>
        ScienceProjectLayout.Validate("coding.write", Arguments(path));

    [Theory]
    [InlineData("analysis/phase2_weyl.py", "analysis/")]
    [InlineData("plots/feld.png", "plots/")]
    [InlineData("proofs/satz.lean", "proofs/")]
    [InlineData("skripte/rechnung.py", "skripte/")]
    [InlineData("reports/bericht.md", "reports/")]
    public void NewFilesOutsideTheLayoutAreRejectedWithTheRightFolders(string path, string folder)
    {
        var exception = Assert.Throws<ArgumentException>(() => ScienceProjectLayout.Validate("coding.write", Arguments(path)));
        Assert.Contains(folder, exception.Message, StringComparison.Ordinal);
        foreach (var expected in new[] { "work/", "work/lean/", "artifacts/", "figures/" })
            Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        // inputs/ is no longer named as a destination (literature is cited, not stored).
        Assert.DoesNotContain("inputs/", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EditsOfExistingFilesAndOtherToolsStayPossible()
    {
        // Older projects keep their files; only newly written files follow the layout.
        ScienceProjectLayout.Validate("coding.edit", Arguments("analysis/phase2_weyl.py"));
        ScienceProjectLayout.Validate("coding.read", Arguments("plots/feld.png"));
    }

    [Fact]
    public void TheResearchStandardDescribesTheSameLayoutForEveryProject()
    {
        var standard = ScienceSkill.Instructions;
        Assert.Contains("research-standard-v4", standard, StringComparison.Ordinal);
        foreach (var folder in ScienceProjectLayout.Folders.Where(static folder => folder != "inputs"))
            Assert.Contains(folder + "/", standard, StringComparison.Ordinal);
        // inputs/ stays writable for older projects, but no instruction points there.
        Assert.DoesNotContain("inputs", standard, StringComparison.Ordinal);
        Assert.Contains("work/lean/", standard, StringComparison.Ordinal);
        Assert.Contains("Keine weiteren Ordner anlegen", standard, StringComparison.Ordinal);
    }

    private static JsonElement Arguments(string path) =>
        JsonSerializer.SerializeToElement(new { path, content = "x" });
}
