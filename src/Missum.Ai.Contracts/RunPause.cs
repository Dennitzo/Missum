namespace Missum.Ai.Contracts;

/// <summary>
/// A prompt of another session takes precedence over this run: the run leaves the model at its next round boundary
/// (at once while it is still waiting for the model or reading its prompt) and continues from its checkpoint after
/// <c>POST /v1/runs/{id}/resume</c>. Its tools keep running; only its model rounds wait.
/// </summary>
/// <param name="State"><c>pauseRequested</c>, <c>paused</c> (left the run queue), <c>resumed</c> or <c>inactive</c>
/// (the run is no longer active, nothing to pause or resume).</param>
public sealed record RunPauseState(string RunId, string State);
