namespace Missum.Ai.Server.Core.Runs;

/// <summary>A file change would collide with the work of an editing subagent; the call did not run.</summary>
internal sealed class SubagentWriteConflictException(string message) : InvalidOperationException(message)
{
    internal const string ErrorCode = "subagent.write_leased";
}
