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
        Assert.Contains("Projektgedächtnis (memory.notes)", offered, StringComparison.Ordinal);
        Assert.Contains("in Lean reservierter Name wie mut", offered, StringComparison.Ordinal);
        Assert.Contains("action=update", offered, StringComparison.Ordinal);
        Assert.Contains("action=delete", offered, StringComparison.Ordinal);
        Assert.DoesNotContain("memory.notes", CompactAgentContextPolicy.Build(Request(mode), []), StringComparison.Ordinal);
    }
}
