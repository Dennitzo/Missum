namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// Which agent uses the computer. There is one mouse, one keyboard and one browser, so a second agent is told so at once
/// instead of waiting. An agent takes the computer with its first Computer-Use call and keeps it between its steps; its
/// next other tool or the end of its run gives it back. In memory: after a restart the first caller takes it again.
/// </summary>
internal sealed class ComputerUseOwner
{
    private readonly object _gate = new();
    private string? _runId;

    /// <summary>Takes the computer for this run; otherwise returns the run that has it.</summary>
    internal string? Take(string runId)
    {
        lock (_gate)
        {
            if (_runId is { } owner && owner != runId) return owner;
            _runId = runId;
            return null;
        }
    }

    internal void Release(string runId)
    {
        lock (_gate)
            if (_runId == runId) _runId = null;
    }
}
