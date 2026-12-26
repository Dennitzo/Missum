using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.App.Services;

/// <summary>One Computer-Use step on a web page of the Missum browser.</summary>
internal sealed record ComputerWebAction(string Kind, int? ElementIndex = null, double? X = null, double? Y = null,
    double? EndX = null, double? EndY = null, string? Url = null, string? Text = null, bool Submit = false, string? Key = null,
    int? ScrollY = null, int? ScrollX = null, int? Seconds = null, string? Modifiers = null, string? Button = null,
    string? WindowAction = null, int? Width = null, int? Height = null);

/// <summary>What closes when a run is done with the Missum browser.</summary>
internal enum ComputerBrowserRelease { None, Tab, Browser }

/// <param name="Element">The name of the element the step acted on.</param>
internal sealed record ComputerWebStepResult(string Kind, bool Success, string Message, string? Element = null);

/// <summary>
/// The state the model gets after a web observation or action: the complete page state (<c>page</c>) or only what
/// changed since the state it saw last (<c>changes</c>).
/// </summary>
internal sealed record ComputerWebState(string ObservationId, JsonObject Content, bool Complete, string? Notice = null);

/// <summary>
/// The Missum browser of Computer-Use: a Chrome or Edge with its own profile, driven over the local Chrome DevTools
/// Protocol. Each chat session works in its own tab; pages are read as compact text with numbered controls (no image,
/// no vision model) and acted on through the DOM, without moving the user's mouse or taking the focus. Nothing leaves
/// the PC except the visited pages themselves.
/// </summary>
internal sealed partial class ComputerBrowser : IAsyncDisposable
{
    internal const int DefaultTextCharacters = 3_000;
    internal const int MaximumTextCharacters = 20_000;
    internal const int MaximumChangedTextCharacters = 1_000;
    internal const string ObservationPrefix = "web-";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private sealed class Tab(string targetId)
    {
        public string TargetId { get; set; } = targetId;
        public ComputerCdpConnection? Page { get; set; }
        public int NextId { get; set; } = 1;
        public int Observations { get; set; }
        public string? BaselineRunId { get; set; }
        public JsonObject? Baseline { get; set; }
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Tab> _tabs = [];
    private readonly string _root;
    private ComputerCdpConnection? _browser;
    private int _port;

    public ComputerBrowser(string? root = null) => _root = root ?? Root;

    /// <summary>Folder of the Missum browser; MISSUM_COMPUTER_BROWSER_ROOT moves it (isolated tests and smokes).</summary>
    internal static string Root => Environment.GetEnvironmentVariable("MISSUM_COMPUTER_BROWSER_ROOT") is { Length: > 0 } root
        ? root
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Missum", "ComputerUse");

    internal string ProfileDirectory => Path.Combine(_root, "Browser");

    /// <summary>Keys for keypress: CDP key, code, Windows virtual key code and typed text.</summary>
    internal static readonly IReadOnlyDictionary<string, (string Key, string Code, int VirtualKey, string? Text)> Keys =
        new Dictionary<string, (string, string, int, string?)>(StringComparer.Ordinal)
        {
            ["enter"] = ("Enter", "Enter", 13, "\r"), ["tab"] = ("Tab", "Tab", 9, null), ["escape"] = ("Escape", "Escape", 27, null),
            ["esc"] = ("Escape", "Escape", 27, null), ["backspace"] = ("Backspace", "Backspace", 8, null), ["delete"] = ("Delete", "Delete", 46, null),
            ["space"] = (" ", "Space", 32, " "), ["arrowup"] = ("ArrowUp", "ArrowUp", 38, null), ["arrowdown"] = ("ArrowDown", "ArrowDown", 40, null),
            ["arrowleft"] = ("ArrowLeft", "ArrowLeft", 37, null), ["arrowright"] = ("ArrowRight", "ArrowRight", 39, null),
            ["up"] = ("ArrowUp", "ArrowUp", 38, null), ["down"] = ("ArrowDown", "ArrowDown", 40, null),
            ["left"] = ("ArrowLeft", "ArrowLeft", 37, null), ["right"] = ("ArrowRight", "ArrowRight", 39, null),
            ["pageup"] = ("PageUp", "PageUp", 33, null), ["pagedown"] = ("PageDown", "PageDown", 34, null),
            ["home"] = ("Home", "Home", 36, null), ["end"] = ("End", "End", 35, null),
        };

    /// <summary>The kinds a web page understands.</summary>
    internal static readonly string[] WebKinds =
        ["navigate", "back", "forward", "click", "double_click", "right_click", "middle_click", "move", "type", "set_value",
            "select", "keypress", "scroll", "drag", "wait"];

    /// <summary>True when this chat session already has its tab (the browser is not started for the question).</summary>
    public bool HasTab(Guid sessionId)
    {
        lock (_tabs) return _tabs.ContainsKey(sessionId);
    }

    /// <summary>The complete visible state of the session's page; later actions report changes against it.</summary>
    public async Task<ComputerWebState> ObserveAsync(Guid sessionId, string runId, int maxText, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var tab = await EnsureTabAsync(sessionId, token).ConfigureAwait(false);
            var page = await SnapshotAsync(tab, maxText, token).ConfigureAwait(false);
            return Remember(tab, runId, page, complete: true);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Searches the whole page for the text, also where it only appears on scrolling or is hidden (see LocateAsync).
    /// When the search had to scroll to find it, the page stays at the find and its state comes along.
    /// </summary>
    public async Task<(JsonObject Search, ComputerWebState? State)> QueryAsync(Guid sessionId, string runId, string query, int maxText,
        CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var tab = await EnsureTabAsync(sessionId, token).ConfigureAwait(false);
            var search = await LocateAsync(tab, query, maxText, token).ConfigureAwait(false);
            if (!search.Moved) return (search.Result, null);
            await EvaluateAsync(tab.Page!, ComputerPageScripts.Library + "window.__missumLib.scrollToHit(0, 'center')", token).ConfigureAwait(false);
            await StillAsync(tab.Page!, token).ConfigureAwait(false);
            if (search.Result["hits"] is JsonArray { Count: > 0 } hits && hits[0] is JsonObject first) first["inView"] = true;
            var snapshot = await SnapshotAsync(tab, DefaultTextCharacters, token).ConfigureAwait(false);
            return (search.Result, Remember(tab, runId, snapshot, complete: false));
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Performs the steps one after the other and stops at the first failure. The page is read once afterwards; the
    /// result names what changed since the state the model saw last, or the complete state after a page change.
    /// </summary>
    public async Task<(IReadOnlyList<ComputerWebStepResult> Steps, ComputerWebState State)> ActAsync(Guid sessionId, string runId,
        IReadOnlyList<ComputerWebAction> actions, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var tab = await EnsureTabAsync(sessionId, token).ConfigureAwait(false);
            var known = await PageTargetsAsync(token).ConfigureAwait(false);
            var steps = new List<ComputerWebStepResult>();
            var mayNavigate = false;
            foreach (var action in actions)
            {
                bool success;
                string message;
                try
                {
                    (success, message) = action.Kind == "window" ? await WindowAsync(tab, action, token).ConfigureAwait(false)
                        : await PerformAsync(tab, action, token).ConfigureAwait(false);
                }
                catch (InvalidOperationException exception) { (success, message) = (false, exception.Message); }
                steps.Add(new(action.Kind, success, message, NameOf(tab, action.ElementIndex)));
                mayNavigate |= action.Kind is "navigate" or "click" or "double_click" or "back" or "forward"
                    || action.Submit || action.Key?.EndsWith("enter", StringComparison.Ordinal) == true;
                if (!success) break;
                if (actions.Count > 1) await Task.Delay(120, token).ConfigureAwait(false);
            }
            await SettleAsync(tab.Page!, mayNavigate, token).ConfigureAwait(false);
            string? notice = null;
            // A page that opens a new tab or window (target=_blank, window.open): the work continues there.
            // target=_blank implies noopener, and such a tab may carry no opener: then the new page that is no
            // session's tab is the one this action opened (the Missum browser belongs to Computer-Use alone).
            var opened = (await PageTargetsAsync(token).ConfigureAwait(false))
                .Where(target => !known.Any(old => old.TargetId == target.TargetId)).ToArray();
            string[] owned;
            lock (_tabs) owned = [.. _tabs.Values.Select(static item => item.TargetId)];
            var popup = opened.LastOrDefault(target => target.OpenerId == tab.TargetId)
                ?? opened.LastOrDefault(target => target.OpenerId is null && !owned.Contains(target.TargetId, StringComparer.Ordinal));
            if (popup is not null)
            {
                await SwitchAsync(tab, popup.TargetId, token).ConfigureAwait(false);
                await SettleAsync(tab.Page!, true, token).ConfigureAwait(false);
                notice = "Die Seite hat einen neuen Tab geöffnet; Computer-Use arbeitet jetzt dort.";
            }
            var snapshot = await SnapshotAsync(tab, DefaultTextCharacters, token).ConfigureAwait(false);
            return (steps, Remember(tab, runId, snapshot, complete: false, notice));
        }
        finally { _gate.Release(); }
    }

    /// <summary>A PNG of the visible part of the session's page in page pixels (the coordinates of elements[].at).</summary>
    public async Task<byte[]> CaptureAsync(Guid sessionId, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var tab = await EnsureTabAsync(sessionId, token).ConfigureAwait(false);
            var page = tab.Page!;
            // A background tab is not painted: only a picture brings it to the front (actions never do).
            if ((await EvaluateAsync(page, "document.visibilityState", token).ConfigureAwait(false)).GetString() != "visible")
                await page.SendAsync("Page.bringToFront", null, CommandTimeout, token).ConfigureAwait(false);
            var metrics = await page.SendAsync("Page.getLayoutMetrics", null, CommandTimeout, token).ConfigureAwait(false);
            var viewport = metrics.TryGetProperty("cssVisualViewport", out var css) ? css : metrics.GetProperty("visualViewport");
            var ratio = (await EvaluateAsync(page, "window.devicePixelRatio", token).ConfigureAwait(false)).GetDouble();
            var shot = await page.SendAsync("Page.captureScreenshot", new
            {
                format = "png", fromSurface = true,
                clip = new
                {
                    x = viewport.GetProperty("pageX").GetDouble(), y = viewport.GetProperty("pageY").GetDouble(),
                    width = viewport.GetProperty("clientWidth").GetDouble(), height = viewport.GetProperty("clientHeight").GetDouble(),
                    scale = ratio > 0 ? 1 / ratio : 1,
                },
            }, CommandTimeout, token).ConfigureAwait(false);
            return Convert.FromBase64String(shot.GetProperty("data").GetString()!);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Closes the browser (or only the tab of this chat) after its run ended, the way a user closes it: Chrome writes
    /// its profile and ends itself. What may close is asked once no step runs any more; the next run waits for the end
    /// here and then starts the browser anew. Never throws and never kills the process.
    /// </summary>
    public async Task ReleaseAsync(Guid sessionId, Func<ComputerBrowserRelease> release)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var what = release();
                if (what == ComputerBrowserRelease.None) return;
                Tab[] closing;
                lock (_tabs)
                {
                    closing = what == ComputerBrowserRelease.Browser ? [.. _tabs.Values] : _tabs.TryGetValue(sessionId, out var own) ? [own] : [];
                    if (what == ComputerBrowserRelease.Browser) _tabs.Clear(); else _tabs.Remove(sessionId);
                }
                foreach (var tab in closing) if (tab.Page is not null) await tab.Page.DisposeAsync().ConfigureAwait(false);
                if (_browser is not { IsOpen: true })
                {
                    // Closed by the user already, or only the connection is gone: it is never started just to be closed.
                    if (await ReadLivePortAsync(Path.Combine(ProfileDirectory, "DevToolsActivePort"), CancellationToken.None).ConfigureAwait(false) is null) return;
                    _ = await ConnectBrowserAsync(CancellationToken.None).ConfigureAwait(false);
                }
                if (what == ComputerBrowserRelease.Tab)
                {
                    foreach (var tab in closing)
                        await _browser!.SendAsync("Target.closeTarget", new { targetId = tab.TargetId }, CommandTimeout, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                using var process = await BrowserProcessAsync(CancellationToken.None).ConfigureAwait(false);
                try { await _browser!.SendAsync("Browser.close", null, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception exception) when (IsConnectionEnd(exception)) { } // It may be gone before it answers.
                if (process is not null)
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { } // Still busy: the next run connects to it or starts a new one.
                }
                await _browser!.DisposeAsync().ConfigureAwait(false);
                _browser = null;
            }
            finally { _gate.Release(); }
        }
        catch (Exception exception) when (IsConnectionEnd(exception)) { }
    }

    private static bool IsConnectionEnd(Exception exception) => exception is InvalidOperationException or HttpRequestException or IOException
        or System.Net.WebSockets.WebSocketException or OperationCanceledException or TimeoutException or KeyNotFoundException or JsonException;

    private async Task<Process?> BrowserProcessAsync(CancellationToken token)
    {
        var info = await _browser!.SendAsync("SystemInfo.getProcessInfo", null, CommandTimeout, token).ConfigureAwait(false);
        foreach (var process in info.GetProperty("processInfo").EnumerateArray())
            if (process.GetProperty("type").GetString() == "browser")
            {
                try { return Process.GetProcessById(process.GetProperty("id").GetInt32()); }
                catch (ArgumentException) { return null; }
            }
        return null;
    }

    /// <summary>The process id of the running Missum browser; null when it is not running (it is never started for this).</summary>
    public async Task<int?> ProcessIdAsync(CancellationToken token)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false)) return null;
        try
        {
            if (_browser is not { IsOpen: true } browser)
            {
                if (await ReadLivePortAsync(Path.Combine(ProfileDirectory, "DevToolsActivePort"), token).ConfigureAwait(false) is null) return null;
                browser = await ConnectBrowserAsync(token).ConfigureAwait(false);
            }
            var info = await browser.SendAsync("SystemInfo.getProcessInfo", null, CommandTimeout, token).ConfigureAwait(false);
            foreach (var process in info.GetProperty("processInfo").EnumerateArray())
                if (process.GetProperty("type").GetString() == "browser") return process.GetProperty("id").GetInt32();
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException
            or System.Net.WebSockets.WebSocketException or KeyNotFoundException)
        {
            return null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>What the model knows an element of the page by; null for one without a label.</summary>
    private static string? NameOf(Tab tab, int? index) => index is null || tab.Baseline?["elements"] is not JsonArray elements ? null
        : elements.OfType<JsonObject>().FirstOrDefault(item => item["i"]?.GetValue<int>() == index) is { } element
            ? (element["text"] ?? element["placeholder"])?.GetValue<string>() : null;

    /// <summary>Remembers the snapshot as the state the model knows and returns what the model gets.</summary>
    private static ComputerWebState Remember(Tab tab, string runId, JsonObject snapshot, bool complete, string? notice = null)
    {
        if (snapshot["next"]?.GetValue<int>() is { } next && next > tab.NextId) tab.NextId = next;
        var previous = tab.BaselineRunId == runId ? tab.Baseline : null;
        var changes = complete || previous is null ? null : ComputerWebDiff.Changes(previous, snapshot);
        tab.Baseline = snapshot;
        tab.BaselineRunId = runId;
        var id = ObservationPrefix + (++tab.Observations).ToString(CultureInfo.InvariantCulture);
        return changes is null
            ? new(id, ComputerWebDiff.Public(snapshot), true, notice)
            : new(id, changes, false, notice);
    }

    /// <summary>Maximizes, resizes, restores or minimizes the window of the Missum browser (no desktop control needed).</summary>
    private async Task<(bool, string)> WindowAsync(Tab tab, ComputerWebAction action, CancellationToken token)
    {
        if (action.WindowAction == "focus")
        {
            await tab.Page!.SendAsync("Page.bringToFront", null, CommandTimeout, token).ConfigureAwait(false);
            return (true, "Das Browserfenster ist vorn.");
        }
        var window = await _browser!.SendAsync("Browser.getWindowForTarget", new { targetId = tab.TargetId }, CommandTimeout, token).ConfigureAwait(false);
        var windowId = window.GetProperty("windowId").GetInt32();
        // The browser takes a size only for a window in its normal state.
        var state = action.WindowAction switch { "maximize" => "maximized", "minimize" => "minimized", _ => "normal" };
        await _browser.SendAsync("Browser.setWindowBounds", new { windowId, bounds = new { windowState = state } }, CommandTimeout, token).ConfigureAwait(false);
        if (action.WindowAction == "resize")
            await _browser.SendAsync("Browser.setWindowBounds", new { windowId, bounds = new { width = action.Width, height = action.Height } }, CommandTimeout, token).ConfigureAwait(false);
        await Task.Delay(250, token).ConfigureAwait(false);
        var bounds = (await _browser.SendAsync("Browser.getWindowBounds", new { windowId }, CommandTimeout, token).ConfigureAwait(false)).GetProperty("bounds");
        var now = bounds.GetProperty("windowState").GetString();
        if (now == "minimized") return (true, "Das Browserfenster ist minimiert.");
        return (now == state, FormattableString.Invariant(
            $"Das Browserfenster ist jetzt {bounds.GetProperty("width").GetInt32()} × {bounds.GetProperty("height").GetInt32()} Pixel groß{(now == "maximized" ? " (maximiert)" : "")}."));
    }

    private static async Task<(bool, string)> PerformAsync(Tab tab, ComputerWebAction action, CancellationToken token)
    {
        var page = tab.Page!;
        switch (action.Kind)
        {
            case "navigate":
            {
                var result = await page.SendAsync("Page.navigate", new { url = action.Url }, CommandTimeout, token).ConfigureAwait(false);
                return result.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } text
                    ? (false, "Die Seite konnte nicht geöffnet werden (" + text + "): " + action.Url)
                    : (true, "Geöffnet: " + action.Url);
            }
            case "back" or "forward":
            {
                var history = await page.SendAsync("Page.getNavigationHistory", null, CommandTimeout, token).ConfigureAwait(false);
                var index = history.GetProperty("currentIndex").GetInt32() + (action.Kind == "back" ? -1 : 1);
                var entries = history.GetProperty("entries");
                if (index < 0 || index >= entries.GetArrayLength())
                    return (false, action.Kind == "back" ? "Es gibt keine vorherige Seite." : "Es gibt keine nächste Seite.");
                await page.SendAsync("Page.navigateToHistoryEntry", new { entryId = entries[index].GetProperty("id").GetInt32() },
                    CommandTimeout, token).ConfigureAwait(false);
                return (true, action.Kind == "back" ? "Zurück" : "Vorwärts");
            }
            case "wait":
                await Task.Delay(TimeSpan.FromSeconds(action.Seconds ?? 2), token).ConfigureAwait(false);
                return (true, $"{action.Seconds ?? 2} s gewartet");
            case "scroll":
            {
                var y = action.ScrollY is { } pixels && pixels != 0 ? pixels.ToString(CultureInfo.InvariantCulture)
                    : action.ScrollX is { } sideways && sideways != 0 ? "0" : "Math.round(innerHeight * 0.8)";
                var x = (action.ScrollX ?? 0).ToString(CultureInfo.InvariantCulture);
                // Jump to a text instead of scrolling screen by screen; found wherever and however the page loads it.
                if (action.ElementIndex is null && action.Text is { Length: > 0 } wanted)
                    return await ScrollToTextAsync(tab, wanted.Trim(), token).ConfigureAwait(false);
                var script = action.ElementIndex is { } index
                    ? $"(() => {{ const e = {Find(index)}; if (!e) return false; e.scrollBy({x}, {y}); return true; }})()"
                    : $"(() => {{ window.scrollBy({x}, {y}); return true; }})()";
                var scrolled = await EvaluateAsync(page, script, token).ConfigureAwait(false);
                return scrolled.ValueKind == JsonValueKind.True ? (true, "Gescrollt") : (false, Missing(action.ElementIndex));
            }
            case "keypress":
                return await PressAsync(page, action.Key!, token).ConfigureAwait(false)
                    ? (true, "Taste " + action.Key)
                    : (false, "Unbekannte Taste " + action.Key + ". Möglich: " + string.Join(", ", Keys.Keys) + ", Buchstaben, Ziffern, f1 bis f12, mit ctrl+, shift+ oder alt+.");
            case "select":
            {
                var script = $$"""
                    (() => { const e = {{Find(action.ElementIndex!.Value)}};
                      if (!e || e.tagName !== 'SELECT') return 'missing';
                      const want = {{JsonSerializer.Serialize(action.Text!.Trim().ToLowerInvariant())}};
                      const o = [...e.options].find(o => o.text.trim().toLowerCase() === want || o.value.toLowerCase() === want)
                        || [...e.options].find(o => o.text.toLowerCase().includes(want));
                      if (!o) return 'nooption';
                      e.value = o.value; e.dispatchEvent(new Event('input', {bubbles: true})); e.dispatchEvent(new Event('change', {bubbles: true}));
                      return 'ok'; })()
                    """;
                var outcome = (await EvaluateAsync(page, script, token).ConfigureAwait(false)).GetString();
                return outcome switch
                {
                    "ok" => (true, "Ausgewählt: " + action.Text),
                    "nooption" => (false, "Die Auswahlliste enthält keine Option „" + action.Text + "“."),
                    _ => (false, Missing(action.ElementIndex) + " (keine Auswahlliste)"),
                };
            }
            case "type" or "set_value" when action.ElementIndex is null && action.X is null:
            {
                if (await SetControlAsync(tab, action, token).ConfigureAwait(false) is { } focused) return focused;
                // Into the focused field, as it is.
                if (action.Text!.Length > 0)
                    await page.SendAsync("Input.insertText", new { text = action.Text }, CommandTimeout, token).ConfigureAwait(false);
                if (action.Submit) await PressAsync(page, "enter", token).ConfigureAwait(false);
                return (true, "Eingegeben" + (action.Submit ? " und abgeschickt" : ""));
            }
            default:
            {
                if (action.Kind is "type" or "set_value" && await SetControlAsync(tab, action, token).ConfigureAwait(false) is { } control) return control;
                var target = await PointAsync(page, action.ElementIndex, action.X, action.Y, token).ConfigureAwait(false);
                if (target is not var (x, y, hidden, covered)) return (false, Missing(action.ElementIndex));
                var modifiers = Modifiers(action.Modifiers);
                if (action.Kind == "drag")
                {
                    if (action.EndX is not { } endX || action.EndY is not { } endY) return (false, "drag benötigt endX und endY.");
                    var button = action.Button ?? "left";
                    await MouseAsync(page, "mouseMoved", x, y, "none", 0, modifiers, token).ConfigureAwait(false);
                    await MouseAsync(page, "mousePressed", x, y, button, 1, modifiers, token).ConfigureAwait(false);
                    for (var step = 1; step <= 8; step++)
                        await MouseAsync(page, "mouseMoved", x + (endX - x) * step / 8, y + (endY - y) * step / 8, button, 0, modifiers, token).ConfigureAwait(false);
                    await MouseAsync(page, "mouseReleased", endX, endY, button, 1, modifiers, token).ConfigureAwait(false);
                    return (true, "Gezogen");
                }
                if (action.Kind == "move")
                {
                    await MouseAsync(page, "mouseMoved", x, y, "none", 0, modifiers, token).ConfigureAwait(false);
                    return (true, "Zeiger bewegt");
                }
                var (name, count) = action.Kind switch
                {
                    "double_click" => ("left", 2), "right_click" => ("right", 1), "middle_click" => ("middle", 1), _ => ("left", 1),
                };
                // Something else lies over the element (a banner, a page still moving): the click goes to the element itself.
                if (hidden || covered)
                    await SyntheticClickAsync(page, covered ? action.ElementIndex : null, x, y, name, count, token).ConfigureAwait(false);
                else
                {
                    await MouseAsync(page, "mouseMoved", x, y, "none", 0, modifiers, token).ConfigureAwait(false);
                    for (var click = 1; click <= count; click++)
                    {
                        await MouseAsync(page, "mousePressed", x, y, name, click, modifiers, token).ConfigureAwait(false);
                        await MouseAsync(page, "mouseReleased", x, y, name, click, modifiers, token).ConfigureAwait(false);
                    }
                }
                var what = action.ElementIndex is { } element ? "Element " + element.ToString(CultureInfo.InvariantCulture)
                    : FormattableString.Invariant($"Punkt {x:0},{y:0}");
                if (action.Kind is not ("type" or "set_value"))
                    return (true, (action.Kind == "click" ? "Geklickt: " : action.Kind.Replace('_', ' ') + ": ") + what);
                const string Content = "(() => { const e = document.activeElement; return e && (e.tagName === 'INPUT' || e.tagName === 'TEXTAREA') ? e.value : null; })()";
                // type replaces the field's content with the text.
                await EvaluateAsync(page, action.ElementIndex is { } field
                    ? $$"""(() => { const e = {{Find(field)}}; if (!e) return; e.focus(); if (typeof e.select === 'function') e.select(); else document.execCommand('selectAll'); })()"""
                    : "(() => { const e = document.activeElement; if (e && typeof e.select === 'function') e.select(); else document.execCommand('selectAll'); })()",
                    token).ConfigureAwait(false);
                var before = await EvaluateAsync(page, Content, token).ConfigureAwait(false);
                if (action.Text!.Length == 0) await PressAsync(page, "backspace", token).ConfigureAwait(false);
                else await page.SendAsync("Input.insertText", new { text = action.Text }, CommandTimeout, token).ConfigureAwait(false);
                // A field that is read-only or takes only certain characters drops the text without an error.
                if (before.ValueKind == JsonValueKind.String)
                {
                    var after = await EvaluateAsync(page, Content, token).ConfigureAwait(false);
                    if (after.ValueKind == JsonValueKind.String && after.GetString() == before.GetString()
                        && !string.Equals(Line(after.GetString()), Line(action.Text), StringComparison.Ordinal))
                        return (false, "Das Feld hat die Eingabe nicht angenommen; sein Inhalt ist unverändert (" + what + ").");
                }
                if (action.Submit) await PressAsync(page, "enter", token).ConfigureAwait(false);
                return (true, "Eingegeben in " + what + (action.Submit ? " und abgeschickt" : ""));
            }
        }

        static string Line(string? value) => (value ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);

        static string Missing(int? index) => index is null
            ? "Das Ziel liegt außerhalb der Seite."
            : $"Element {index} gibt es auf der aktuellen Seite nicht mehr. Beobachte die Seite erneut.";
    }

    /// <summary>
    /// Sets a control that takes no typed text (slider, colour, date and time fields, selection list) to the value.
    /// Null for ordinary text fields. The answer names the value the control really has afterwards.
    /// </summary>
    private static async Task<(bool, string)?> SetControlAsync(Tab tab, ComputerWebAction action, CancellationToken token)
    {
        var page = tab.Page!;
        var element = action.ElementIndex is { } index ? Find(index)
            : action.X is { } x && action.Y is { } y ? FormattableString.Invariant($"document.elementFromPoint({x}, {y})")
            : "document.activeElement";
        var script = ComputerPageScripts.Library + $$"""
            (async () => { const e = {{element}}, L = window.__missumLib;
              if (!e || e.nodeType !== 1) return { kind: 'text' };
              if (e.tagName === 'SELECT') return { kind: 'select', i: L.number(e, L.liveIds()) };
              const type = (e.type || '').toLowerCase();
              if (e.tagName !== 'INPUT') return { kind: e.getAttribute('role') === 'slider' ? 'slider' : 'text' };
              if (!['range', 'color', 'date', 'time', 'datetime-local', 'month', 'week'].includes(type)) return { kind: 'text' };
              if (e.disabled || e.readOnly && type !== 'range' && type !== 'color') return { kind: 'locked' };
              let want = {{JsonSerializer.Serialize(action.Text!.Trim())}};
              if (type === 'range') { want = want.replace(',', '.'); if (want === '' || !Number.isFinite(Number(want))) return { kind: 'invalid', type, value: e.value }; }
              if (type === 'color') want = want.toLowerCase();
              // The setter of the browser, not the one a framework (React) puts over it: only then does it notice the change.
              const set = Object.getOwnPropertyDescriptor(e.ownerDocument.defaultView.HTMLInputElement.prototype, 'value').set;
              const before = e.value;
              e.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
              e.focus();
              set.call(e, want);
              if (type === 'color' ? e.value !== want : want !== '' && e.value === '') { set.call(e, before); return { kind: 'invalid', type, value: before }; }
              if (e.value !== before) {
                e.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
                e.dispatchEvent(new Event('change', { bubbles: true }));
                await L.sleep(60);
              }
              const step = e.step === 'any' ? 0 : Number(e.step) || 1;
              const near = type !== 'range' || Math.abs(Number(e.value) - Number(want)) <= step / 2 + 1e-9;
              return { kind: 'set', type, value: e.value, near, range: type === 'range' ? (e.min || '0') + ' bis ' + (e.max || '100') + ', Schritt ' + (e.step || '1') : '' }; })()
            """;
        var answer = await EvaluateAsync(page, script, token).ConfigureAwait(false);
        string Field(string name) => answer.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
        switch (answer.ValueKind == JsonValueKind.Object ? Field("kind") : "text")
        {
            case "select":
                return await PerformAsync(tab, new ComputerWebAction("select", ElementIndex: answer.GetProperty("i").GetInt32(), Text: action.Text), token).ConfigureAwait(false);
            case "slider":
                return (false, "Dieser Schieberegler nimmt keinen Text an. Klicke ihn an und stelle ihn mit keypress left/right, home/end oder mit drag ein.");
            case "locked":
                return (false, "Dieses Feld ist gesperrt; sein Wert ist unverändert.");
            case "invalid":
                return (false, "Der Wert „" + action.Text + "“ passt nicht; das Feld steht weiter auf „" + Field("value") + "“. Erwartet: " + Field("type") switch
                {
                    "range" => "eine Zahl", "color" => "eine Farbe wie #ff8800", "date" => "JJJJ-MM-TT", "time" => "HH:MM",
                    "datetime-local" => "JJJJ-MM-TTTHH:MM", "month" => "JJJJ-MM", _ => "JJJJ-Www",
                } + ".");
            case "set":
                if (!answer.GetProperty("near").GetBoolean())
                    return (false, "Der Regler steht jetzt auf " + Field("value") + ", nicht auf " + action.Text + ". Möglich: " + Field("range") + ".");
                if (action.Submit) await PressAsync(page, "enter", token).ConfigureAwait(false);
                return (true, "Eingestellt: " + Field("value"));
            default:
                return null;
        }
    }

    /// <summary>
    /// The element with this number. A page that draws an element anew (React and similar re-create nodes on every
    /// change) loses the number on the node: the page script then gives it back to the new node of the same identity.
    /// </summary>
    internal static string Find(int index) => FormattableString.Invariant(
        $"(window.__missumFind ? window.__missumFind({index}) : document.querySelector('[data-missum-id=\"{index}\"]'))");

    /// <summary>
    /// The centre of the element in the viewport (also inside shadow roots and same-origin frames) or the given point.
    /// An element outside the window or hidden in a scroll area is scrolled into view first, and it must stand still
    /// before the click: a page still scrolling (smooth scrolling after a jump) would move it away under the pointer.
    /// Covered means the point hits another element than this one.
    /// </summary>
    private static async Task<(double X, double Y, bool Hidden, bool Covered)?> PointAsync(ComputerCdpConnection page, int? element,
        double? x, double? y, CancellationToken token)
    {
        var script = element is { } index
            ? ComputerPageScripts.Library + FormattableString.Invariant($$"""
                (async () => { const L = window.__missumLib, e = L.find({{index}}); if (!e) return null;
                  const hitTest = () => { const local = e.getBoundingClientRect(), scope = e.getRootNode().elementFromPoint ? e.getRootNode() : e.ownerDocument;
                    const hit = scope.elementFromPoint(local.left + local.width / 2, local.top + local.height / 2);
                    return !!hit && (hit === e || L.within(e, hit) || L.within(hit, e)); };
                  let r = L.rectOf(e);
                  if (r.top < 0 || r.left < 0 || r.bottom > innerHeight || r.right > innerWidth || !hitTest())
                    e.scrollIntoView({block: 'center', inline: 'center', behavior: 'instant'});
                  for (let i = 0; i < 40; i++) {
                    await L.sleep(40);
                    const n = L.rectOf(e), still = n.top === r.top && n.left === r.left;
                    r = n; if (still) break;
                  }
                  return {x: r.left + r.width / 2, y: r.top + r.height / 2, hidden: document.visibilityState !== 'visible', covered: !hitTest()}; })()
                """)
            : FormattableString.Invariant($$"""
                (() => ({{x}} >= 0 && {{y}} >= 0 && {{x}} < innerWidth && {{y}} < innerHeight)
                  ? {x: {{x}}, y: {{y}}, hidden: document.visibilityState !== 'visible', covered: false} : null)()
                """);
        var point = await EvaluateAsync(page, script, token).ConfigureAwait(false);
        return point.ValueKind == JsonValueKind.Object
            ? (point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), point.GetProperty("hidden").GetBoolean(),
                point.GetProperty("covered").GetBoolean())
            : null;
    }

    private static Task<JsonElement> MouseAsync(ComputerCdpConnection page, string type, double x, double y, string button, int clickCount,
        int modifiers, CancellationToken token) =>
        page.SendAsync("Input.dispatchMouseEvent", new { type, x, y, button, clickCount, modifiers }, CommandTimeout, token);

    /// <summary>
    /// A background tab gets no real input: the click is dispatched to the element at the point, or to the numbered
    /// element itself when something else covers it.
    /// </summary>
    private static Task<JsonElement> SyntheticClickAsync(ComputerCdpConnection page, int? element, double x, double y, string button, int count,
        CancellationToken token)
    {
        var code = button switch { "right" => 2, "middle" => 1, _ => 0 };
        var target = element is { } index ? Find(index) : FormattableString.Invariant($"document.elementFromPoint({x}, {y})");
        return EvaluateAsync(page, FormattableString.Invariant($$"""
            (() => { const e = {{target}}; if (!e) return false;
              const o = {bubbles: true, cancelable: true, composed: true, clientX: {{x}}, clientY: {{y}}, button: {{code}}, view: window};
              for (let i = 0; i < {{count}}; i++) {
                e.dispatchEvent(new PointerEvent('pointerdown', o)); e.dispatchEvent(new MouseEvent('mousedown', o));
                if (typeof e.focus === 'function') e.focus();
                e.dispatchEvent(new PointerEvent('pointerup', o)); e.dispatchEvent(new MouseEvent('mouseup', o));
                e.dispatchEvent(new MouseEvent({{(code == 2 ? "'contextmenu'" : "'click'")}}, o));
              }
              if ({{count}} > 1) e.dispatchEvent(new MouseEvent('dblclick', o));
              return true; })()
            """), token);
    }

    /// <summary>CDP modifier bits: alt 1, ctrl 2, meta 4, shift 8.</summary>
    internal static int Modifiers(string? text)
    {
        var bits = 0;
        foreach (var part in (text ?? "").ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            bits |= part switch { "alt" => 1, "ctrl" or "control" or "strg" => 2, "meta" or "cmd" or "win" => 4, "shift" or "umschalt" => 8, _ => 0 };
        return bits;
    }

    /// <summary>A key with optional modifiers (ctrl+a, shift+tab, enter, f5); false when the key is unknown.</summary>
    private static async Task<bool> PressAsync(ComputerCdpConnection page, string combination, CancellationToken token)
    {
        if (ParseKey(combination) is not var (key, code, virtualKey, text, modifiers)) return false;
        await page.SendAsync("Input.dispatchKeyEvent", new { type = text is null ? "rawKeyDown" : "keyDown", key, code,
            windowsVirtualKeyCode = virtualKey, text, modifiers }, CommandTimeout, token).ConfigureAwait(false);
        await page.SendAsync("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = virtualKey, modifiers },
            CommandTimeout, token).ConfigureAwait(false);
        return true;
    }

    internal static (string Key, string Code, int VirtualKey, string? Text, int Modifiers)? ParseKey(string combination)
    {
        var parts = combination.ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        var modifiers = Modifiers(string.Join('+', parts[..^1]));
        if (parts.Length > 1 && modifiers == 0) return null;
        var name = parts[^1];
        if (Keys.TryGetValue(name, out var known))
            return (known.Key, known.Code, known.VirtualKey, modifiers is 0 or 8 ? known.Text : null, modifiers);
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
        {
            var upper = char.ToUpperInvariant(name[0]);
            var typed = (modifiers & 8) != 0 ? upper.ToString() : name;
            return (typed, char.IsAsciiLetter(upper) ? "Key" + upper : "Digit" + upper, upper, (modifiers & ~8) == 0 ? typed : null, modifiers);
        }
        if (name.Length is 2 or 3 && name[0] == 'f' && int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var function)
            && function is >= 1 and <= 12)
            return ("F" + function.ToString(CultureInfo.InvariantCulture), "F" + function.ToString(CultureInfo.InvariantCulture), 111 + function, null, modifiers);
        return null;
    }

    /// <summary>Waits briefly for a page that may be loading; never fails, a slow page is reported as it is.</summary>
    private static async Task SettleAsync(ComputerCdpConnection page, bool mayNavigate, CancellationToken token)
    {
        await Task.Delay(mayNavigate ? 500 : 200, token).ConfigureAwait(false);
        if (!mayNavigate)
        {
            await StillAsync(page, token).ConfigureAwait(false);
            return;
        }
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                var state = await EvaluateAsync(page, "document.readyState", token).ConfigureAwait(false);
                if (state.ValueKind == JsonValueKind.String && state.GetString() == "complete") break;
            }
            catch (InvalidOperationException) { } // The old document is gone while the new one loads.
            await Task.Delay(300, token).ConfigureAwait(false);
        }
        await Task.Delay(300, token).ConfigureAwait(false);
        await StillAsync(page, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits (at most about two seconds) until the page has stopped scrolling: a jump to an anchor on a page with
    /// smooth scrolling keeps moving after the action, and the page state must show where things end up.
    /// </summary>
    private static async Task StillAsync(ComputerCdpConnection page, CancellationToken token)
    {
        try
        {
            await EvaluateAsync(page, """
                (async () => {
                  const where = () => { const s = document.scrollingElement || document.documentElement; return s.scrollTop + ':' + s.scrollLeft; };
                  let last = where();
                  for (let i = 0; i < 40; i++) {
                    await new Promise(done => setTimeout(done, 50));
                    const now = where(); if (now === last) return true; last = now;
                  }
                  return false; })()
                """, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { } // A page that is just being replaced has nothing to wait for.
    }

    private static async Task<JsonObject> SnapshotAsync(Tab tab, int maxText, CancellationToken token)
    {
        var options = JsonSerializer.Serialize(new { maxElements = 120, maxText, @base = tab.NextId });
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var value = await EvaluateAsync(tab.Page!, ComputerPageScripts.Snapshot.Replace("__OPTIONS__", options, StringComparison.Ordinal), token).ConfigureAwait(false);
                if (value.ValueKind == JsonValueKind.Object) return JsonNode.Parse(value.GetRawText())!.AsObject();
            }
            catch (InvalidOperationException) when (attempt < 3) { }
            if (attempt >= 3) throw new InvalidOperationException("Die Seite konnte nicht gelesen werden.");
            await Task.Delay(700, token).ConfigureAwait(false);
        }
    }

    private static async Task<JsonElement> EvaluateAsync(ComputerCdpConnection page, string expression, CancellationToken token)
    {
        var result = await page.SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true },
            CommandTimeout, token).ConfigureAwait(false);
        if (result.TryGetProperty("exceptionDetails", out var failure))
            throw new InvalidOperationException("Seitenskript fehlgeschlagen: " + (failure.TryGetProperty("text", out var text) ? text.GetString() : "unbekannt"));
        return result.TryGetProperty("result", out var remote) && remote.TryGetProperty("value", out var value) ? value.Clone() : default;
    }

    private sealed record PageTarget(string TargetId, string Url, string? OpenerId);

    private async Task<IReadOnlyList<PageTarget>> PageTargetsAsync(CancellationToken token)
    {
        var browser = await ConnectBrowserAsync(token).ConfigureAwait(false);
        var targets = await browser.SendAsync("Target.getTargets", null, CommandTimeout, token).ConfigureAwait(false);
        return targets.GetProperty("targetInfos").EnumerateArray()
            .Where(static target => target.GetProperty("type").GetString() == "page")
            .Select(static target => new PageTarget(target.GetProperty("targetId").GetString()!, target.GetProperty("url").GetString() ?? "",
                target.TryGetProperty("openerId", out var opener) ? opener.GetString() : null))
            .Where(static target => !target.Url.StartsWith("devtools://", StringComparison.Ordinal))
            .ToArray();
    }

    /// <summary>The session's own tab; created (or the browser started) when it does not exist yet or was closed.</summary>
    private async Task<Tab> EnsureTabAsync(Guid sessionId, CancellationToken token)
    {
        Tab? tab;
        lock (_tabs) _tabs.TryGetValue(sessionId, out tab);
        if (tab?.Page is { IsOpen: true } && _browser is { IsOpen: true }) return tab;
        var targets = await PageTargetsAsync(token).ConfigureAwait(false);
        // Connecting may have found a new browser process, which forgets the tabs of the old one.
        lock (_tabs) _tabs.TryGetValue(sessionId, out tab);
        if (tab is null || !targets.Any(target => target.TargetId == tab.TargetId))
        {
            string[] taken;
            lock (_tabs) taken = _tabs.Values.Select(static item => item.TargetId).ToArray();
            // The empty first tab of a freshly started browser is used before a new one is opened.
            var targetId = targets.FirstOrDefault(target => target.Url is "about:blank" or "chrome://newtab/" or "edge://newtab/"
                && !taken.Contains(target.TargetId))?.TargetId;
            if (targetId is null)
            {
                var created = await _browser!.SendAsync("Target.createTarget", new { url = "about:blank" }, CommandTimeout, token).ConfigureAwait(false);
                targetId = created.GetProperty("targetId").GetString()!;
            }
            if (tab?.Page is not null) await tab.Page.DisposeAsync().ConfigureAwait(false);
            tab = new Tab(targetId);
            lock (_tabs) _tabs[sessionId] = tab;
        }
        await SwitchAsync(tab, tab.TargetId, token).ConfigureAwait(false);
        return tab;
    }

    private async Task SwitchAsync(Tab tab, string targetId, CancellationToken token)
    {
        if (tab.Page is not null) await tab.Page.DisposeAsync().ConfigureAwait(false);
        tab.Page = null;
        tab.TargetId = targetId;
        tab.Page = await ComputerCdpConnection.ConnectAsync(new Uri(FormattableString.Invariant(
            $"ws://127.0.0.1:{_port}/devtools/page/{Uri.EscapeDataString(targetId)}")), token).ConfigureAwait(false);
        await tab.Page.SendAsync("Page.enable", null, CommandTimeout, token).ConfigureAwait(false);
    }

    /// <summary>The browser-wide DevTools connection; starts the Missum browser when it is not running.</summary>
    private async Task<ComputerCdpConnection> ConnectBrowserAsync(CancellationToken token)
    {
        if (_browser is { IsOpen: true } open) return open;
        if (_browser is not null) await _browser.DisposeAsync().ConfigureAwait(false);
        _browser = null;
        for (var attempt = 1; ; attempt++)
        {
            var port = await EnsureBrowserAsync(token).ConfigureAwait(false);
            if (port != _port)
            {
                // Another browser process: its tabs are new ones.
                Tab[] stale;
                lock (_tabs) { stale = [.. _tabs.Values]; _tabs.Clear(); }
                foreach (var tab in stale) if (tab.Page is not null) await tab.Page.DisposeAsync().ConfigureAwait(false);
                _port = port;
            }
            try
            {
                using var version = JsonDocument.Parse(await Http.GetStringAsync(
                    FormattableString.Invariant($"http://127.0.0.1:{port}/json/version"), token).ConfigureAwait(false));
                _browser = await ComputerCdpConnection.ConnectAsync(new Uri(version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!), token)
                    .ConfigureAwait(false);
                return _browser;
            }
            catch (Exception exception) when (attempt < 3 && !token.IsCancellationRequested
                && exception is HttpRequestException or System.Net.WebSockets.WebSocketException or IOException)
            {
                // The browser was just closing (its window closed a moment ago): wait until it is gone, then start it anew.
                await Task.Delay(TimeSpan.FromMilliseconds(600 * attempt), token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The DevTools port of the running Missum browser; starts Chrome or Edge with its own profile if needed.</summary>
    private async Task<int> EnsureBrowserAsync(CancellationToken token)
    {
        var profile = ProfileDirectory;
        var portFile = Path.Combine(profile, "DevToolsActivePort");
        if (await ReadLivePortAsync(portFile, token).ConfigureAwait(false) is { } running) return running;
        var browser = FindBrowser(File.Exists)
            ?? throw new InvalidOperationException("Für den Missum-Browser von Computer-Use wurde weder Google Chrome noch Microsoft Edge gefunden.");
        MigrateEarlierProfile(profile);
        Directory.CreateDirectory(profile);
        if (File.Exists(portFile)) File.Delete(portFile);
        TurnOffTranslation(profile);
        // Its own profile: the user's browser, sign-ins and tabs stay untouched; DevTools listens on loopback only.
        // Pages keep running while the window is covered or in the background, so DOM actions never need the focus.
        // Scrolling is instant, so a search that scrolls through a page waits for content, not for animations.
        // Started through the shell so the long-lived browser inherits none of Missum's handles.
        var arguments = string.Join(' ', new[] { "--remote-debugging-port=0", $"\"--user-data-dir={profile}\"",
            "--no-first-run", "--no-default-browser-check", "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding", "--disable-background-timer-throttling", "--disable-smooth-scrolling",
            "--disable-features=Translate,CalculateNativeWinOcclusion", "--window-size=1280,900", "about:blank" });
        using (Process.Start(new ProcessStartInfo(browser, arguments) { UseShellExecute = true })) { }
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(250, token).ConfigureAwait(false);
            if (await ReadLivePortAsync(portFile, token).ConfigureAwait(false) is { } port) return port;
        }
        throw new InvalidOperationException("Der Missum-Browser ist nicht rechtzeitig gestartet. Schließe ein offenes Missum-Browser-Fenster und versuche es erneut.");
    }

    /// <summary>
    /// Turns off the offer to translate foreign pages in the settings of the Missum browser's own profile: its bubble
    /// covers the page, and current versions no longer heed the command line switch. Only while the browser is closed.
    /// </summary>
    internal static void TurnOffTranslation(string profile)
    {
        var path = Path.Combine(profile, "Default", "Preferences");
        try
        {
            var settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : [];
            if (settings is null) return;
            if (settings["translate"] is not JsonObject translate) settings["translate"] = translate = [];
            if (translate["enabled"] is JsonValue value && value.TryGetValue(out bool enabled) && !enabled) return;
            translate["enabled"] = false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".missum.tmp";
            File.WriteAllText(temporary, settings.ToJsonString());
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { } // The browser still works, with the offer.
    }

    /// <summary>The profile of the earlier Browser-Use tool moves once (with its sign-ins) to the Missum browser.</summary>
    private void MigrateEarlierProfile(string profile)
    {
        if (Environment.GetEnvironmentVariable("MISSUM_COMPUTER_BROWSER_ROOT") is { Length: > 0 } || Directory.Exists(profile)) return;
        var earlier = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Missum", "BrowserUse");
        try
        {
            if (Directory.Exists(Path.Combine(earlier, "profile")))
            {
                Directory.CreateDirectory(_root);
                Directory.Move(Path.Combine(earlier, "profile"), profile);
                if (!Directory.EnumerateFileSystemEntries(earlier).Any()) Directory.Delete(earlier);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // In use: a new profile instead.
    }

    private static async Task<int?> ReadLivePortAsync(string portFile, CancellationToken token)
    {
        try
        {
            if (!File.Exists(portFile)) return null;
            string? first;
            // Chrome keeps the file open; share it for reading.
            using (var stream = new FileStream(portFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                first = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) return null;
            using var response = await Http.GetAsync($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/json/version", token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? port : null;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Google Chrome first, then Microsoft Edge.</summary>
    internal static string? FindBrowser(Func<string, bool> exists)
    {
        string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        string[] candidates =
        [
            Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Folder(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Folder(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Folder(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
        ];
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && exists(path));
    }

    public async ValueTask DisposeAsync()
    {
        Tab[] tabs;
        lock (_tabs) { tabs = [.. _tabs.Values]; _tabs.Clear(); }
        foreach (var tab in tabs) if (tab.Page is not null) await tab.Page.DisposeAsync().ConfigureAwait(false);
        if (_browser is not null) await _browser.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
