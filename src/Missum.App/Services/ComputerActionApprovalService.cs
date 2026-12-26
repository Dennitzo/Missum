namespace Missum.App.Services;

/// <summary>Bridges a run-bound desktop request to the native chat without executing input itself.</summary>
public sealed class ComputerActionApprovalService : IComputerActionApproval
{
    private readonly object _gate = new();
    private PendingComputerApproval? _pending;
    private Guid _activeSession;
    private string? _activeRun;
    private readonly HashSet<string> _endedRuns = new(StringComparer.Ordinal);
    // Each session keeps its own status bar and stop control. The main agent and the subagents of a session use the
    // computer in turn: the bar stays until the last of them ends.
    private readonly Dictionary<Guid, List<string>> _activeRuns = [];

    public event Action? Changed;

    public ComputerApprovalView Snapshot()
    {
        lock (_gate) return new(_activeSession, _activeRun, _pending);
    }

    /// <summary>The Computer-Use run currently active in this session, if any.</summary>
    public string? ActiveRunFor(Guid sessionId)
    {
        lock (_gate) return _activeRuns.GetValueOrDefault(sessionId)?[^1];
    }

    public Task<bool> ActivateAsync(Guid sessionId, string runId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        cancellationToken.ThrowIfCancellationRequested();
        var changed = false;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_endedRuns.Contains(runId)) return Task.FromResult(false);
            // A newer run takes over the desktop; runs of other sessions are never refused.
            _activeSession = sessionId;
            _activeRun = runId;
            if (!_activeRuns.TryGetValue(sessionId, out var runs)) _activeRuns[sessionId] = runs = [];
            if (!runs.Contains(runId, StringComparer.Ordinal)) { runs.Add(runId); changed = true; }
        }
        if (changed) NotifyChanged();
        return Task.FromResult(true);
    }

    public Task<ComputerActionDecision> RequestAsync(ComputerApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (_activeSession != request.SessionId || !string.Equals(_activeRun, request.RunId, StringComparison.Ordinal))
                throw new InvalidOperationException("Computer-Use ist für diesen Lauf nicht freigegeben.");
        }
        return AwaitDecisionAsync(new PendingComputerApproval(Guid.NewGuid(), request.SessionId, request.RunId, false, request), cancellationToken);
    }

    public bool Decide(Guid id, Guid sessionId, string runId, ComputerActionDecision decision)
    {
        TaskCompletionSource<ComputerActionDecision>? completion;
        lock (_gate)
        {
            if (_pending is not { } pending || pending.Id != id || pending.SessionId != sessionId ||
                !string.Equals(pending.RunId, runId, StringComparison.Ordinal) ||
                (pending.IsActivation && decision == ComputerActionDecision.ManualDone)) return false;
            completion = pending.Completion;
        }
        return completion.TrySetResult(decision);
    }

    public void EndRun(string runId)
    {
        TaskCompletionSource<ComputerActionDecision>? completion = null;
        lock (_gate)
        {
            _endedRuns.Add(runId);
            if (string.Equals(_activeRun, runId, StringComparison.Ordinal)) { _activeRun = null; _activeSession = Guid.Empty; }
            foreach (var (session, runs) in _activeRuns.ToArray())
                if (runs.Remove(runId) && runs.Count == 0) _activeRuns.Remove(session);
            if (_pending is { } pending && string.Equals(pending.RunId, runId, StringComparison.Ordinal)) completion = pending.Completion;
        }
        completion?.TrySetResult(ComputerActionDecision.Cancel);
        NotifyChanged();
    }

    /// <summary>Ends Computer-Use of every agent of this session.</summary>
    public void EndSession(Guid sessionId)
    {
        string[] runs;
        lock (_gate) runs = [.. _activeRuns.GetValueOrDefault(sessionId) ?? []];
        foreach (var runId in runs) EndRun(runId);
    }

    private async Task<ComputerActionDecision> AwaitDecisionAsync(PendingComputerApproval request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_endedRuns.Contains(request.RunId))
                throw new InvalidOperationException("Dieser Computer-Use-Lauf wurde bereits beendet.");
            if (_pending is not null) throw new InvalidOperationException("Eine Computer-Use-Freigabe wartet bereits.");
            _pending = request;
        }
        NotifyChanged();
        using var registration = token.Register(() => request.Completion.TrySetCanceled(token));
        try { return await request.Completion.Task.ConfigureAwait(false); }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_pending, request)) _pending = null; }
            NotifyChanged();
        }
    }

    private void NotifyChanged() => Changed?.Invoke();
}

public sealed class PendingComputerApproval(Guid id, Guid sessionId, string runId, bool isActivation, ComputerApprovalRequest? request)
{
    public Guid Id { get; } = id;
    public Guid SessionId { get; } = sessionId;
    public string RunId { get; } = runId;
    public bool IsActivation { get; } = isActivation;
    public ComputerApprovalRequest? Request { get; } = request;
    internal TaskCompletionSource<ComputerActionDecision> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed record ComputerApprovalView(Guid ActiveSession, string? ActiveRun, PendingComputerApproval? Pending);
