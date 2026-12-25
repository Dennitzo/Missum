using System.Globalization;
using System.Text.Json;
using Missum.Core.Coding;

namespace Missum.App.Services;

/// <summary>One running background process of a session, derived from its tool step. Images also tell how far they are.</summary>
internal sealed record BackgroundProcessEntry(Guid SessionId, string MessageId, string StepId, string Tool,
    string Summary, DateTimeOffset? StartedAt, DateTimeOffset UpdatedAt, string? AgentId, string Progress = "")
{
    /// <summary>Processes that end sooner never enter the sidebar; its content would only jump for them.</summary>
    public static readonly TimeSpan ShownAfter = TimeSpan.FromSeconds(5);

    /// <summary>How long this process still stays out of the sidebar; zero or less once it is shown.</summary>
    public TimeSpan TimeUntilShown(DateTimeOffset now) => (StartedAt ?? UpdatedAt) + ShownAfter - now;

    /// <summary>An image that waits for an earlier one is not running yet.</summary>
    public bool IsWaiting => Progress.StartsWith("wartet", StringComparison.Ordinal);

    /// <summary>Tool label plus command line, e.g. "Befehl: dotnet test Missum.sln".</summary>
    public string Title => Summary.Length > 0 ? BackgroundProcessTools.Label(Tool) + ": " + Summary : BackgroundProcessTools.Label(Tool);

    public string StatusText(DateTimeOffset now) => IsWaiting ? Progress
        : BackgroundProcessTools.RunningSince(StartedAt, now) + (Progress.Length > 0 ? " · " + Progress : "");
}

/// <summary>
/// The running background processes of the open sessions, derived only from tool steps of detachable
/// tools (message snapshots plus live tool-step events). A step leaves the list as soon as an observation
/// reports any non-running status; older observations can never bring a finished process back.
/// Server tool steps such as process.status/output/stop are not processes.
/// </summary>
internal sealed class BackgroundProcessList
{
    private readonly Dictionary<(Guid SessionId, string StepId), BackgroundProcessEntry> _running = [];
    private readonly Dictionary<(Guid SessionId, string StepId), (DateTimeOffset UpdatedAt, bool Running)> _observed = [];

    public int Count => _running.Count;

    /// <summary>Observes one tool step. Returns true when the running list changed.</summary>
    public bool Observe(Guid sessionId, string messageId, JsonElement step, string? agentId = null)
    {
        if (sessionId == Guid.Empty || step.ValueKind != JsonValueKind.Object) return false;
        var id = Text(step, "id");
        var tool = Text(step, "tool");
        if (id.Length == 0 || !BackgroundProcessTools.IsDetachable(tool)) return false;
        var key = (sessionId, id);
        var running = Text(step, "status") is "running";
        var updatedAt = Time(step, "updatedAt") ?? Time(step, "completedAt") ?? Time(step, "startedAt") ?? DateTimeOffset.MinValue;
        if (_observed.TryGetValue(key, out var previous)
            && (updatedAt < previous.UpdatedAt || updatedAt == previous.UpdatedAt && running && !previous.Running)) return false;
        _observed[key] = (updatedAt, running);
        if (!running) return _running.Remove(key);
        var header = step.TryGetProperty("displayHeader", out var display) && display.ValueKind == JsonValueKind.Object ? display : default;
        var summary = Text(header, "summary");
        if (summary.Length == 0 && step.TryGetProperty("inputJson", out var inputJson) && inputJson.ValueKind == JsonValueKind.String)
            summary = CommandLine(tool, inputJson.GetString());
        var progress = tool == BackgroundProcessTools.ImageTool ? ImageProgress(step) : "";
        if (progress.Length == 0 && _running.TryGetValue(key, out var shown)) progress = shown.Progress;
        agentId ??= Text(step, "agentId") is { Length: > 0 } stepAgent ? stepAgent : null;
        var entry = new BackgroundProcessEntry(sessionId, messageId, id, tool, summary,
            Time(step, "startedAt") ?? (_running.TryGetValue(key, out var known) ? known.StartedAt : null), updatedAt, agentId, progress);
        if (_running.TryGetValue(key, out var existing) && existing == entry) return false;
        _running[key] = entry;
        return true;
    }

    /// <summary>Observes every step of a message (snapshot, committed message or subagent transcript).</summary>
    public bool ObserveMessage(Guid sessionId, JsonElement message, string? agentId = null)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("toolSteps", out var steps)
            || steps.ValueKind != JsonValueKind.Array) return false;
        var messageId = Text(message, "id");
        // A finished message cannot own a running process, even if an interrupted
        // application left one of its stored steps in the running state.
        var finished = Text(message, "status") is "completed" or "cancelled" or "failed" or "interrupted";
        var changed = false;
        foreach (var step in steps.EnumerateArray())
        {
            if (!finished || step.ValueKind != JsonValueKind.Object || Text(step, "status") != "running")
                changed |= Observe(sessionId, messageId, step, agentId);
            else if (BackgroundProcessTools.IsDetachable(Text(step, "tool")) && Text(step, "id") is { Length: > 0 } id)
            {
                var key = (sessionId, id);
                var updatedAt = Time(step, "updatedAt") ?? DateTimeOffset.MinValue;
                if (!_observed.TryGetValue(key, out var previous) || previous.UpdatedAt <= updatedAt)
                    _observed[key] = (updatedAt, false);
                changed |= _running.Remove(key);
            }
        }
        return changed;
    }

    /// <summary>The owning run ended: none of its steps can still be running.</summary>
    public bool EndRun(Guid sessionId, string? agentId = null)
    {
        var ended = _running.Where(item => item.Key.SessionId == sessionId && item.Value.AgentId == agentId).Select(item => item.Key).ToArray();
        foreach (var key in ended)
        {
            _running.Remove(key);
            _observed[key] = (_observed.TryGetValue(key, out var seen) ? seen.UpdatedAt : DateTimeOffset.MinValue, false);
        }
        return ended.Length > 0;
    }

    /// <summary>Running processes of one session, oldest first, optionally filtered by their owner's activity.</summary>
    public IReadOnlyList<BackgroundProcessEntry> Running(Guid sessionId, Func<BackgroundProcessEntry, bool>? isActive = null) =>
        _running.Values.Where(entry => entry.SessionId == sessionId && (isActive?.Invoke(entry) ?? true))
            .OrderBy(entry => entry.StartedAt ?? DateTimeOffset.MaxValue).ThenBy(entry => entry.StepId, StringComparer.Ordinal).ToArray();

    private static string ImageProgress(JsonElement step)
    {
        var output = Text(step, "outputJson");
        if (output.Length == 0) return "";
        try
        {
            using var document = JsonDocument.Parse(output);
            return Text(document.RootElement, "progress");
        }
        catch (JsonException) { return ""; }
    }

    private static string CommandLine(string tool, string? inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson)) return "";
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            return tool == BackgroundProcessTools.ImageTool ? Missum.Ai.Contracts.ImageSettings.DescribeOrder(document.RootElement)
                : BackgroundProcessTools.FormatCommandLine(document.RootElement);
        }
        catch (JsonException) { return ""; }
    }

    private static string Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? "" : "";

    private static DateTimeOffset? Time(JsonElement value, string name) =>
        DateTimeOffset.TryParse(Text(value, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time : null;
}
