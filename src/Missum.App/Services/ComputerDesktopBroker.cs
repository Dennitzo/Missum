using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Missum.App.Services;

public enum ComputerActionDecision { Execute, ManualDone, Cancel }

public sealed record ComputerApprovalRequest(Guid SessionId, string RunId, string ObservationId,
    string Action, string TargetTitle, int? X, int? Y, string? Text);

public interface IComputerActionApproval
{
    Task<bool> ActivateAsync(Guid sessionId, string runId, CancellationToken cancellationToken);
    Task<ComputerActionDecision> RequestAsync(ComputerApprovalRequest request, CancellationToken cancellationToken);
}

public sealed record ComputerWindow(string Id, string Title, int ProcessId, long ProcessStartTimeUtcTicks,
    int X, int Y, int Width, int Height, string Process = "");

public sealed record ComputerImageRegion(int X, int Y, int Width, int Height);

public sealed record ComputerViewport(double Width, double Height, double ScrollX, double ScrollY, string Device);

public sealed record ComputerObservation(string ObservationId, byte[] Content, string ContentType,
    int Width, int Height, int DesktopX, int DesktopY, int DesktopWidth, int DesktopHeight,
    string ForegroundTitle, int ForegroundProcessId, IReadOnlyList<ComputerWindow> Windows,
    ComputerImageRegion? ImageRegion = null, string? Url = null, ComputerViewport? Viewport = null,
    System.Text.Json.JsonElement? Elements = null, ComputerApp? App = null, bool Grid = false);

public sealed record ComputerAction(string ObservationId, string Kind, double? X = null, double? Y = null,
    double? EndX = null, double? EndY = null, int? ImageWidth = null, int? ImageHeight = null,
    string? Text = null, string? Key = null, int? ScrollY = null, string? WindowId = null,
    string? CoordinateSpace = null, int? ElementIndex = null, int? ScrollX = null, string? Target = null,
    string? Arguments = null, string? WindowAction = null, string? Button = null, string? Modifiers = null,
    int? Width = null, int? Height = null, int? Seconds = null)
{
    /// <summary>How long a wait lasts.</summary>
    internal int WaitSeconds => Seconds ?? 2;
}

public sealed record ComputerElement(string Name, int ControlType, int ProcessId, bool IsEnabled, bool IsPassword, string RuntimeId = "");

/// <param name="Outcome">What this step did in one short sentence, for a chain of steps; null when there is nothing to add.</param>
/// <param name="Target">The name of the control the step acted on.</param>
public sealed record ComputerActionResult(string Status, string Message, ComputerElement? Element = null, ComputerAfter? After = null,
    string? Outcome = null, string? Target = null);

/// <summary>The control a step acted on and what it holds now, in one sentence (null when it holds nothing).</summary>
/// <param name="ScrolledList">The step scrolled a list, whose entries can also be chosen by their names.</param>
internal sealed record ComputerTargetState(string Name, string? Held, bool ScrolledList = false);

/// <summary>What an action changed on the desktop, so the model can verify it before the next step.</summary>
public sealed record ComputerAfter(string ForegroundTitle, string ForegroundProcess, IReadOnlyList<string> OpenedWindows,
    IReadOnlyList<string> ClosedWindows, string? Focus);

internal sealed record ComputerFrame(ComputerObservation Public, byte[] PhysicalPixels,
    ComputerWindow? Foreground, nint FocusHandle, ComputerElement? FocusedElement, DateTimeOffset CapturedAt,
    IReadOnlyList<ComputerUiTarget>? Targets = null, ComputerWindow? Subject = null);

internal interface IComputerDesktopPlatform
{
    Task<ComputerFrame> CaptureAsync(CancellationToken cancellationToken);
    Task<ComputerFrame> CaptureWindowAsync(CancellationToken cancellationToken) => CaptureAsync(cancellationToken);
    Task ExecuteAsync(ComputerFrame frame, ComputerAction action, bool approved, CancellationToken cancellationToken);
    Task<ComputerElement> InspectAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken);
    /// <summary>Describes the desktop after an action (new or closed windows, foreground, focus).</summary>
    Task<ComputerAfter?> DescribeAsync(ComputerFrame frame, CancellationToken cancellationToken) => Task.FromResult<ComputerAfter?>(null);
    /// <summary>The control the action went to and what it holds now (a tick, a value); null when no control is known there.</summary>
    Task<ComputerTargetState?> DescribeTargetAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken) =>
        Task.FromResult<ComputerTargetState?>(null);
    /// <summary>The size and state of the window after a window action; null when it is unknown.</summary>
    string? DescribeWindow(ComputerFrame frame, ComputerAction action) => null;
    /// <summary>The process of the window a window observation would show now (null when there is none).</summary>
    int? SubjectProcessId() => null;
}

/// <summary>
/// Serializes input and owns a run-bound desktop session. Computer-Use controls the real desktop
/// directly: actions run without per-action approvals and without waiting for a particular
/// foreground window; the user stops Computer-Use with "Stoppen". An observation stays usable for further
/// actions until the next observation replaces it; the model decides when to look again.
/// </summary>
public sealed class ComputerDesktopBroker : IDisposable
{
    /// <summary>
    /// How long one observation authorizes an action. Local vision models need minutes to read a
    /// 4K desktop and decide; 60 s failed every action. Staleness is still caught where it matters:
    /// the foreground revision must match and the platform re-checks the pixels at the target point.
    /// </summary>
    internal static readonly TimeSpan ObservationLifetime = TimeSpan.FromMinutes(15);

    internal const string StoppedByUserMessage = "Der Nutzer hat Computer-Use gestoppt. Für den Rest dieses Auftrags steht es weder "
        + "dir noch anderen Agenten zur Verfügung: Arbeite ohne Computer-Use weiter und nenne am Ende, was dadurch offen bleibt.";

    private sealed class Session(Guid sessionId, string runId, IComputerForegroundMonitor monitor)
    {
        public Guid SessionId { get; } = sessionId;
        public string RunId { get; } = runId;
        public CancellationTokenSource Lifetime { get; } = new();
        public bool Activated { get; set; }
        public ComputerFrame? Frame { get; set; }
        public IComputerForegroundMonitor Monitor { get; } = monitor;
        public long FrameRevision { get; set; }
        /// <summary>Where the agent works now: "web" (the Missum browser) or "desktop".</summary>
        public string? Surface { get; set; }
        /// <summary>Where the run scrolled last: the window and the place in its picture (0 to 1 on each axis).</summary>
        public (string? Window, double X, double Y)? Scrolled { get; set; }
        /// <summary>How the run counts coordinates, once it has said so.</summary>
        public string? CoordinateSpace { get; set; }
        /// <summary>The run has worked in the Missum browser, which closes with the last such run.</summary>
        public bool UsedBrowser { get; set; }
    }

    private readonly IComputerActionApproval _approval;
    private readonly IComputerDesktopPlatform _desktop;
    private readonly Func<IComputerForegroundMonitor> _monitorFactory;
    private readonly ConcurrentDictionary<(Guid, string), Session> _sessions = new();
    private readonly HashSet<(Guid, string)> _endedRuns = [];
    private readonly HashSet<Guid> _stoppedChats = [];
    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public ComputerDesktopBroker(IComputerActionApproval approval, DesktopScreenshotService screenshots)
        : this(approval, new WindowsComputerDesktopPlatform(screenshots)) { } // No foreground hook: the user may work in other windows meanwhile.

    internal ComputerDesktopBroker(IComputerActionApproval approval, IComputerDesktopPlatform desktop,
        Func<IComputerForegroundMonitor>? monitorFactory = null, ComputerBrowser? browser = null)
    {
        _approval = approval;
        _desktop = desktop;
        _monitorFactory = monitorFactory ?? (static () => new NoComputerForegroundMonitor());
        Browser = browser ?? new ComputerBrowser();
    }

    /// <summary>The Missum browser: web pages of Computer-Use, one tab per chat session.</summary>
    internal ComputerBrowser Browser { get; }

    /// <summary>The surface the run works on now ("web" or "desktop"); null before its first step.</summary>
    internal string? Surface(Guid sessionId, string runId) => GetSession(sessionId, runId).Surface;

    /// <summary>Ends with Computer-Use of this run, so a step under way stops when the user stops Computer-Use.</summary>
    internal CancellationToken Lifetime(Guid sessionId, string runId) => GetSession(sessionId, runId).Lifetime.Token;

    internal void SetSurface(Guid sessionId, string runId, string surface)
    {
        var session = GetSession(sessionId, runId);
        session.Surface = surface;
        if (surface == "web") session.UsedBrowser = true;
    }

    /// <summary>
    /// What may close now: nothing while another run of the chat works in the browser, only the chat's tab while a run
    /// of another chat does, otherwise the whole browser.
    /// </summary>
    internal ComputerBrowserRelease ReleaseFor(Guid sessionId)
    {
        var working = _sessions.Values.Where(static session => session.UsedBrowser).ToArray();
        return working.Any(session => session.SessionId == sessionId) ? ComputerBrowserRelease.None
            : working.Length > 0 ? ComputerBrowserRelease.Tab : ComputerBrowserRelease.Browser;
    }

    /// <summary>Completes when the Missum browser has closed after the runs that ended so far.</summary>
    internal Task BrowserClosed { get; private set; } = Task.CompletedTask;

    /// <summary>The process of the window a window observation would show now.</summary>
    internal int? SubjectProcessId()
    {
        try { return _desktop.SubjectProcessId(); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    public void Begin(Guid sessionId, string runId)
    {
        if (sessionId == Guid.Empty || string.IsNullOrWhiteSpace(runId))
            throw new ArgumentException("Computer-Use benötigt eine Sitzung und einen Lauf.");
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stoppedChats.Contains(sessionId)) throw new UnauthorizedAccessException(StoppedByUserMessage);
            if (_endedRuns.Contains((sessionId, runId)))
                throw new UnauthorizedAccessException("Dieser Computerlauf wurde bereits beendet; ein neuer Lauf ist erforderlich.");
            _sessions.GetOrAdd((sessionId, runId), _ => new Session(sessionId, runId, _monitorFactory()));
        }
    }

    public Task<ComputerObservation> ObserveAsync(Guid sessionId, string runId, CancellationToken cancellationToken = default) =>
        ObserveAsync(sessionId, runId, "desktop", cancellationToken);

    public async Task<ComputerObservation> ObserveAsync(Guid sessionId, string runId, string scope, CancellationToken cancellationToken = default)
    {
        if (scope is not ("desktop" or "window")) throw new ArgumentException("Beobachtungsbereich muss desktop oder window sein.", nameof(scope));
        var session = GetSession(sessionId, runId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            // A failed or interrupted new capture must never leave an older frame usable.
            session.Frame = null;
            if (!session.Activated)
            {
                if (!await _approval.ActivateAsync(sessionId, runId, linked.Token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("Computer-Use wurde nicht freigegeben.");
                linked.Token.ThrowIfCancellationRequested();
                session.Activated = true;
            }
            var frame = scope == "window" ? await _desktop.CaptureWindowAsync(linked.Token).ConfigureAwait(false)
                : await _desktop.CaptureAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            session.Monitor.Expect(frame.Foreground?.Id);
            session.Frame = frame;
            session.FrameRevision = session.Monitor.Revision;
            return frame.Public;
        }
        finally { _gate.Release(); }
    }

    public async Task<ComputerActionResult> ExecuteAsync(Guid sessionId, string runId, ComputerAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var session = GetSession(sessionId, runId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var kind = action.Kind.ToLowerInvariant();
            // Starting a program, waiting and a window named by its id need no picture of the screen.
            var frameless = kind is "launch" or "wait" || kind is "window" or "focus" && !string.IsNullOrWhiteSpace(action.WindowId);
            // A run has one observation, the latest: a call that names none means that one.
            var frame = session.Frame is { } latest
                && (frameless || string.IsNullOrEmpty(action.ObservationId) || latest.Public.ObservationId == action.ObservationId)
                    ? latest : frameless ? NoFrame : null;
            if (frame is null)
                throw new InvalidOperationException(string.IsNullOrEmpty(action.ObservationId)
                    ? "Elemente und Koordinaten beziehen sich auf eine Beobachtung. Beobachte das Fenster zuerst mit computer.observe."
                    : "Die Beobachtung ist nicht mehr gültig. Beobachte den Desktop erneut.");
            if (!frameless && DateTimeOffset.UtcNow - frame.CapturedAt > ObservationLifetime)
                throw new InvalidOperationException("Die Beobachtung ist abgelaufen. Beobachte den Desktop erneut.");
            // A run that has said how it counts coordinates goes on counting that way.
            if (action is { CoordinateSpace: null, X: not null }) action = action with { CoordinateSpace = session.CoordinateSpace };
            else if (action.CoordinateSpace is "pixels" or "normalized1000") session.CoordinateSpace = action.CoordinateSpace;
            action = NormalizeCoordinates(kind == "scroll" ? CompleteScroll(action, frame, session.Scrolled) : action, frame.Public);
            ValidateAction(action, frame.Public, frame.Targets?.Count ?? 0);
            if (kind == "focus" && frame != NoFrame && !frame.Public.Windows.Any(window => window.Id == action.WindowId))
                throw new InvalidOperationException("Das anzusteuernde Fenster gehört nicht zur aktuellen Beobachtung.");
            if (!session.Activated)
            {
                if (!await _approval.ActivateAsync(sessionId, runId, linked.Token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("Computer-Use wurde nicht freigegeben.");
                session.Activated = true;
            }
            if (kind == "inspect")
            {
                var element = await _desktop.InspectAsync(frame, action, linked.Token).ConfigureAwait(false);
                return new("completed", "Zugängliches UI-Element gelesen.", element);
            }
            // Direct desktop control: no approval step and no foreground lock. The user can stop the
            // run at any time; Missum never steers its own window (checked by the platform).
            if (kind == "focus") session.Monitor.Expect(action.WindowId);
            var applied = action;
            if (kind == "type" && action is { ElementIndex: null, X: not null })
            {
                // Text for a place without a number goes there: a click puts the cursor into it first.
                await _desktop.ExecuteAsync(frame, action with { Kind = "click", Text = null }, true, linked.Token).ConfigureAwait(false);
                applied = action with { X = null, Y = null };
            }
            await _desktop.ExecuteAsync(frame, applied, true, linked.Token).ConfigureAwait(false);
            var waited = action.WaitSeconds + " s gewartet.";
            if (kind == "wait" && frame == NoFrame) return new("completed", waited, Outcome: waited);
            if (kind == "scroll")
                session.Scrolled = frame.Targets?.FirstOrDefault(item => item.Index == action.ElementIndex) is { } scrolled
                    ? (frame.Subject?.Id, (scrolled.ImageX + scrolled.ImageWidth / 2d) / frame.Public.Width, (scrolled.ImageY + scrolled.ImageHeight / 2d) / frame.Public.Height)
                    : action is { X: { } atX, Y: { } atY } ? (frame.Subject?.Id, atX / frame.Public.Width, atY / frame.Public.Height) : session.Scrolled;
            ComputerAfter? after = null;
            ComputerTargetState? target = null;
            try
            {
                after = await _desktop.DescribeAsync(frame, linked.Token).ConfigureAwait(false);
                if (kind is not ("launch" or "window" or "focus" or "wait"))
                    target = await _desktop.DescribeTargetAsync(frame, action, linked.Token).ConfigureAwait(false);
            }
            // The action already happened: a failed description must not report it as failed (the model would repeat it).
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { }
            if (kind == "launch")
                return new("completed", "Programm gestartet. " + LookAtProgram, null, after, "Programm gestartet.");
            if (kind == "wait") return new("completed", waited + " " + LookAgain, null, after, waited);
            // What the window really did: programs may refuse a size or not be resizable at all.
            if (kind == "window" && action.WindowAction != "close" && _desktop.DescribeWindow(frame, action) is { } window)
                return new("completed", window + " " + LookAtWindow, null, after, window);
            return new("completed", "Aktion ausgeführt. " + (target?.Held is { } held ? held + " " : "") + (target?.ScrolledList == true ? EntriesByName + " " : "") + LookAgain, null, after,
                target?.Held, target?.Name);
        }
        finally { session.Monitor.AllowMissum(false); _gate.Release(); }
    }

    public void End(Guid sessionId, string runId)
    {
        Session? session;
        lock (_lifecycle)
        {
            _endedRuns.Add((sessionId, runId));
            _sessions.TryRemove((sessionId, runId), out session);
        }
        if (session is not null)
        {
            session.Frame = null;
            session.Lifetime.Cancel();
            session.Monitor.Dispose();
            // The agent is done: its browser closes properly (sign-ins are saved), after the step under way has stopped.
            if (session.UsedBrowser)
                lock (_lifecycle)
                    BrowserClosed = Task.WhenAll(BrowserClosed, Task.Run(() => Browser.ReleaseAsync(sessionId, () => ReleaseFor(sessionId))));
        }
    }

    /// <summary>
    /// The user stops Computer-Use: it ends at once for every agent of this chat and stays away until
    /// <see cref="AllowAgain"/>. A run that has just ended leaves nothing to stop.
    /// </summary>
    public void Stop(Guid sessionId)
    {
        (Guid, string)[] working;
        lock (_lifecycle)
        {
            working = [.. _sessions.Keys.Where(key => key.Item1 == sessionId)];
            if (working.Length > 0) _stoppedChats.Add(sessionId);
        }
        foreach (var (session, runId) in working) End(session, runId);
    }

    /// <summary>The chat's next order may use Computer-Use again.</summary>
    public void AllowAgain(Guid sessionId)
    {
        lock (_lifecycle) _stoppedChats.Remove(sessionId);
    }

    public void Dispose()
    {
        lock (_lifecycle) _disposed = true;
        foreach (var key in _sessions.Keys) End(key.Item1, key.Item2);
        _gate.Dispose();
        _ = BrowserClosed.ContinueWith(_ => Browser.DisposeAsync().AsTask(), TaskScheduler.Default);
    }

    /// <summary>
    /// The most one action types. Keystrokes hold back the user's own mouse and keyboard while they last and go to whatever
    /// window is in front once that hold ends (<see cref="ComputerInputHold.MaximumHold"/>): this many take a few seconds.
    /// </summary>
    internal const int MaximumTypedCharacters = 4096;

    // What a result tells the model to do next.
    private const string LookAgain = "Prüfe after; beobachte den Desktop erneut, wenn du den neuen Zustand sehen willst.";
    private const string LookAtWindow = "Beobachte das Fenster erneut, bevor du darin klickst.";
    private const string LookAtProgram = "Beobachte das Fenster, bevor du darin klickst oder tippst.";
    private const string EntriesByName = "Einen Eintrag, der nicht zu sehen ist, wählt auch select mit elementIndex der Liste und text (sein Name).";

    /// <summary>The message of a result without its advice to the model.</summary>
    internal static string ForReader(string message) =>
        new[] { EntriesByName, LookAgain, LookAtWindow, LookAtProgram }.Aggregate(message, static (text, advice) => text.Replace(advice, "", StringComparison.Ordinal)).Trim();

    /// <summary>Stands in for the frame of a launch or wait that comes without an observation.</summary>
    private static readonly ComputerFrame NoFrame = new(
        new ComputerObservation("", [], "image/png", 1, 1, 0, 0, 1, 1, "", 0, []), [], null, 0, null, DateTimeOffset.MinValue);

    private Session GetSession(Guid sessionId, string runId) =>
        _sessions.TryGetValue((sessionId, runId), out var value) ? value
            : throw new UnauthorizedAccessException("Kein aktives Computer-Use für diese Sitzung und diesen Lauf.");

    /// <summary>
    /// A scroll that names no place in the observed window goes on where the run scrolled last in it, else in its middle;
    /// without an amount it moves three notches down. One turn of the wheel reaches Windows as a 16-bit number.
    /// </summary>
    internal static ComputerAction CompleteScroll(ComputerAction action, ComputerFrame frame, (string? Window, double X, double Y)? last)
    {
        static int? Turn(int? amount) => amount is { } value ? Math.Clamp(value, -32_000, 32_000) : null;
        action = action with { ScrollX = Turn(action.ScrollX), ScrollY = action is { ScrollX: null or 0, ScrollY: null or 0 } ? 360 : Turn(action.ScrollY) };
        if (action is not { ElementIndex: null, X: null, Y: null } || frame.Public.ImageRegion is null) return action;
        var (x, y) = last is { } known && known.Window == frame.Subject?.Id ? (known.X, known.Y) : (0.5, 0.5);
        return action with { X = x * frame.Public.Width, Y = y * frame.Public.Height, CoordinateSpace = "pixels" };
    }

    internal static ComputerAction NormalizeCoordinates(ComputerAction action, ComputerObservation frame)
    {
        if (action.CoordinateSpace is null)
        {
            if (action.X is not null || action.Y is not null || action.EndX is not null || action.EndY is not null)
                throw new ArgumentException("Für Koordinaten muss coordinateSpace ausdrücklich 'pixels' oder 'normalized1000' sein; die Aktion wurde nicht ausgeführt.");
            return action;
        }
        if (action.CoordinateSpace == "pixels") return action;
        if (action.CoordinateSpace != "normalized1000")
            throw new ArgumentException("Unbekannter Koordinatenraum. Nutze pixels oder normalized1000.");
        static double? Scale(double? value, int pixels)
        {
            if (value is null) return null;
            if (!double.IsFinite(value.Value) || value.Value < 0 || value.Value >= 1000)
                throw new ArgumentOutOfRangeException(nameof(value), "Normalisierte Koordinaten müssen zwischen 0 und 999 liegen.");
            return value.Value * pixels / 1000d;
        }
        return action with { X = Scale(action.X, frame.Width), Y = Scale(action.Y, frame.Height),
            EndX = Scale(action.EndX, frame.Width), EndY = Scale(action.EndY, frame.Height), CoordinateSpace = "pixels" };
    }

    internal static readonly string[] Kinds =
    [
        "inspect", "move", "click", "double_click", "right_click", "middle_click", "drag", "scroll",
        "type", "set_value", "select", "keypress", "focus", "window", "launch", "wait",
    ];

    /// <summary>Virtual keys of the modifiers held during a pointer action, or null when the text names anything else.</summary>
    internal static IReadOnlyList<ushort>? PointerModifiers(string? modifiers)
    {
        var keys = new List<ushort>();
        foreach (var part in (modifiers ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            ushort key = part.ToLowerInvariant() switch { "ctrl" or "control" or "strg" => 0x11, "shift" or "umschalt" => 0x10, "alt" => 0x12, _ => 0 };
            if (key == 0) return null;
            if (!keys.Contains(key)) keys.Add(key);
        }
        return keys;
    }

    /// <summary>What is wrong with a window action, for program windows and the window of the Missum browser; null when it is fine.</summary>
    internal static string? WindowActionProblem(string? windowAction, int? width, int? height)
    {
        if (!Missum.Core.Extensions.BuiltInExtensionCatalog.ComputerWindowActions.Contains(windowAction, StringComparer.Ordinal))
            return "windowAction muss eines davon sein: " + string.Join(", ", Missum.Core.Extensions.BuiltInExtensionCatalog.ComputerWindowActions) + ".";
        return windowAction == "resize" && (width is not (>= 200 and <= 16000) || height is not (>= 150 and <= 16000))
            ? "resize benötigt width (ab 200) und height (ab 150) in Bildschirmpixeln." : null;
    }

    internal static void ValidateAction(ComputerAction action, ComputerObservation frame, int targetCount = 0)
    {
        var kind = action.Kind?.ToLowerInvariant();
        if (kind is null || !Kinds.Contains(kind))
            throw new ArgumentException("Nicht unterstützte Computeraktion.");
        if ((action.ImageWidth is { } w && w != frame.Width) || (action.ImageHeight is { } h && h != frame.Height))
            throw new InvalidOperationException("Die Bildabmessungen stimmen nicht mit der Beobachtung überein.");
        if (action.ElementIndex is { } index && (index < 1 || index > targetCount))
            throw new ArgumentOutOfRangeException(nameof(action), $"elementIndex {index} gehört nicht zur aktuellen Beobachtung (1–{targetCount}).");
        static bool Within(double? n, int size) => n is { } x && double.IsFinite(x) && x >= 0 && x < size;
        var byElement = action.ElementIndex is not null;
        if (!byElement && (kind is "inspect" or "move" or "click" or "double_click" or "right_click" or "middle_click" or "drag" or "scroll"
            || kind == "type" && (action.X ?? action.Y) is not null))
        {
            if (kind == "scroll" && (action.X is null || action.Y is null))
                throw new ArgumentException("Für scroll sind elementIndex oder x und y im scrollbaren Bereich erforderlich.");
            if (!Within(action.X, frame.Width) || !Within(action.Y, frame.Height))
                throw new ArgumentOutOfRangeException(nameof(action), "Die Koordinate liegt außerhalb der Beobachtung; nutze elementIndex oder x/y.");
        }
        if (kind == "drag" && (!Within(action.EndX, frame.Width) || !Within(action.EndY, frame.Height)))
            throw new ArgumentOutOfRangeException(nameof(action), "Das Drag-Ziel endX/endY liegt außerhalb der Beobachtung.");
        // 3D viewports and canvases navigate with the other mouse buttons and held keys (right drag
        // looks around, alt+drag orbits, middle drag pans); lists select ranges with shift or ctrl.
        if (action.Button is not null && (kind != "drag" || action.Button.ToLowerInvariant() is not ("left" or "right" or "middle")))
            throw new ArgumentException("button gilt für drag und muss left, right oder middle sein.");
        if (action.Modifiers is not null && (kind is not ("drag" or "click" or "double_click" or "right_click" or "middle_click" or "scroll")
            || PointerModifiers(action.Modifiers) is null))
            throw new ArgumentException("modifiers gilt für Mausaktionen und nennt ctrl, shift und alt, verbunden mit +.");
        if (kind == "type" && string.IsNullOrEmpty(action.Text))
            throw new ArgumentException("type benötigt text.");
        if (kind == "type" && action.Text!.Length > MaximumTypedCharacters)
            throw new ArgumentException($"type tippt höchstens {MaximumTypedCharacters} Zeichen, denn so lange ruhen Maus und Tastatur des Nutzers. "
                + "Einen längeren Text setzt set_value mit elementIndex des Feldes in einem Zug.");
        if (kind == "set_value" && (!byElement || action.Text is null))
            throw new ArgumentException("set_value benötigt elementIndex und text.");
        if (kind == "select" && (!byElement || string.IsNullOrWhiteSpace(action.Text)))
            throw new ArgumentException("select benötigt elementIndex der Liste und text (Name der Option).");
        if (kind == "keypress" && (string.IsNullOrWhiteSpace(action.Key) || action.Key.Length > 80))
            throw new ArgumentException("Ungültige Tastenkombination.");
        if (kind == "focus" && string.IsNullOrWhiteSpace(action.WindowId))
            throw new ArgumentException("Für Fensterwechsel ist eine beobachtete Fensterkennung erforderlich.");
        if (kind == "window" && WindowActionProblem(action.WindowAction, action.Width, action.Height) is { } problem)
            throw new ArgumentException(problem);
        if (kind == "launch" && (string.IsNullOrWhiteSpace(action.Target) || action.Target.Length > 1024 || action.Arguments?.Length > 2048))
            throw new ArgumentException("launch benötigt target (Programm, Datei, Ordner, URL oder unreal).");
    }
}
