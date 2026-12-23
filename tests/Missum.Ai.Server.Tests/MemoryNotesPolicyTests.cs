using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Policies;

namespace Missum.Ai.Server.Tests;

/// <summary>The memory.notes rules appear exactly when the app offers the tool.</summary>
public sealed class MemoryNotesPolicyTests
{
    private static RunRequest Request(RunMode mode) => new(
        MissumAiProtocol.Version, mode,
        [new RunMessage("user", [new ContentPart("text", Text: "Prüfe den Lean-Beweis.")])],
        SessionId: "memory-notes-session");

    [Theory]
    [InlineData(RunMode.Coding)]
    [InlineData(RunMode.General)]
    public void TheRulesFollowTheOfferedTool(RunMode mode)
    {
        var offered = CompactAgentContextPolicy.Build(Request(mode), [MemoryNoteToolContract.Name]);
        Assert.Contains("Gedächtnis (memory.notes)", offered, StringComparison.Ordinal);
        Assert.Contains("kind=reasoning_error", offered, StringComparison.Ordinal);
        Assert.Contains("kind=false_assumption", offered, StringComparison.Ordinal);
        Assert.Contains("kind=project_state", offered, StringComparison.Ordinal);
        Assert.Contains("in Lean reservierter Name wie mut", offered, StringComparison.Ordinal);
        Assert.Contains("nur auf Anweisung des Nutzers", offered, StringComparison.Ordinal);
        Assert.Contains("ist deshalb kein Projektstand", offered, StringComparison.Ordinal);
        Assert.Contains("wörtlich in request", offered, StringComparison.Ordinal);
        Assert.Contains("action=update", offered, StringComparison.Ordinal);
        Assert.Contains("action=delete", offered, StringComparison.Ordinal);
        Assert.DoesNotContain("memory.notes", CompactAgentContextPolicy.Build(Request(mode), []), StringComparison.Ordinal);
    }

    [Fact]
    public void ASummaryEndsWithTheProjectStateTheClientKeeps()
    {
        Assert.Contains("PROJEKTSTAND:", Missum.Ai.Server.Core.Coding.CodingContextCompactor.SummaryInstruction, StringComparison.Ordinal);
        var state = Missum.Ai.Server.Core.Coding.CodingContextCompactor.ExtractProjectState(
            "Auftrag: Beweis ergänzen.\nGeändert: Satz3.lean\n\n**PROJEKTSTAND:**\n- Satz 3 ist in Lean bewiesen und geprüft.\n- Offen: Abschnitt 4 der Publikation.\n");
        Assert.Equal("Satz 3 ist in Lean bewiesen und geprüft. Offen: Abschnitt 4 der Publikation.", state);
        Assert.Equal("Satz 3 ist in Lean bewiesen; offen bleibt die Publikation.", Missum.Ai.Server.Core.Coding.CodingContextCompactor.ExtractProjectState(
            "Zusammenfassung …\nProjektstand: Satz 3 ist in Lean bewiesen; offen bleibt die Publikation."));
        Assert.Null(Missum.Ai.Server.Core.Coding.CodingContextCompactor.ExtractProjectState("Nur eine Arbeitszusammenfassung ohne den Abschnitt."));
        Assert.Null(Missum.Ai.Server.Core.Coding.CodingContextCompactor.ExtractProjectState("PROJEKTSTAND:\nzu kurz"));
        var bounded = Missum.Ai.Server.Core.Coding.CodingContextCompactor.ExtractProjectState("PROJEKTSTAND:\n" + new string('x', 5000))!;
        Assert.Equal(Missum.Ai.Server.Core.Coding.CodingContextCompactor.MaximumProjectStateCharacters, bounded.Length);
    }
}
