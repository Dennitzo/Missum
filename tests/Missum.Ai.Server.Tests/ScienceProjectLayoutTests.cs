using System.Text.Json;
using Missum.Ai.Server.Core.Coding;

namespace Missum.Ai.Server.Tests;

public sealed class ScienceProjectLayoutTests
{
    [Theory]
    [InlineData("Publikation.md")]
    [InlineData("Changes.md")]
    [InlineData("./README.md")]
    [InlineData("work/phase2_check.py")]
    [InlineData("work\\lean\\lakefile.toml")]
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

    [Fact]
    public void LeanFilesAreNamedAfterTheProofTheyCarry()
    {
        var standard = ScienceSkill.Instructions;
        Assert.Contains("work/lean/<Ast>/<Beweisname>.lean", standard, StringComparison.Ordinal);
        Assert.Contains("work/lean/Basis/", standard, StringComparison.Ordinal);
        Assert.Contains("Baut auf:", standard, StringComparison.Ordinal);
        Assert.Contains("PascalCase", standard, StringComparison.Ordinal);
        Assert.Contains("endgültige Sätze", standard, StringComparison.Ordinal);
        Assert.Contains("zählen nie als Beleg", standard, StringComparison.Ordinal);
    }

    private const string LeanHeader = "/-\nBeweis: Gowdy-Klammeralgebra\nKapitel: 21\nBaut auf: GeometrieFeld/ADM/AdmZwang\n"
        + "Aussage: Die Zwangsbedingungen schließen.\n-/\ntheorem gowdyKlammeralgebra : True := trivial\n";

    private static JsonElement LeanFile(string path, string content) =>
        JsonSerializer.SerializeToElement(new { path, content });

    [Fact]
    public void NewLeanFilesJoinTheProofWebWithBranchNameAndHeader()
    {
        ScienceProjectLayout.Validate("coding.write", LeanFile("work/lean/GeometrieFeld/Gowdy/GowdyKlammeralgebra.lean", LeanHeader));
        ScienceProjectLayout.Validate("coding.write", LeanFile("work/lean/Basis/Fuehrungsgleichung.lean", LeanHeader));
        // Existing flat files of older projects can still be edited.
        ScienceProjectLayout.Validate("coding.edit", Arguments("work/lean/GowdyAlgebra.lean"));

        var flat = Assert.Throws<ArgumentException>(() =>
            ScienceProjectLayout.Validate("coding.write", LeanFile("work/lean/GowdyKlammeralgebra.lean", LeanHeader)));
        Assert.Contains("work/lean/<Ast>/<Beweisname>.lean", flat.Message, StringComparison.Ordinal);
        var generic = Assert.Throws<ArgumentException>(() =>
            ScienceProjectLayout.Validate("coding.write", LeanFile("work/lean/Basis/Proof8458364771e1246f.lean", LeanHeader)));
        Assert.Contains("kein Beweisname", generic.Message, StringComparison.Ordinal);
        var header = Assert.Throws<ArgumentException>(() =>
            ScienceProjectLayout.Validate("coding.write", LeanFile("work/lean/Basis/Fuehrungsgleichung.lean", "theorem t : True := trivial\n")));
        Assert.Contains("Kapitel:", header.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() =>
            ScienceProjectLayout.Validate("coding.write", LeanFile("work/lean/.missum/receipts/x.json", "{}")));
    }

    private static JsonElement Arguments(string path) =>
        JsonSerializer.SerializeToElement(new { path, content = "x" });
}
