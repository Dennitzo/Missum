using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>Another agent uses the computer; the Computer-Use call did not run.</summary>
internal sealed class ComputerInUseException(string message) : InvalidOperationException(message)
{
    internal const string ErrorCode = ComputerUseTools.InUseErrorCode;
}
