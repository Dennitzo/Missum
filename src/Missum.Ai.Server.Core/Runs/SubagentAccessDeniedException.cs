namespace Missum.Ai.Server.Core.Runs;

/// <summary>A subagent called a tool its access level does not include; the call did not run.</summary>
internal sealed class SubagentAccessDeniedException(string message) : InvalidOperationException(message)
{
    internal const string ErrorCode = "subagent.access_denied";
}
