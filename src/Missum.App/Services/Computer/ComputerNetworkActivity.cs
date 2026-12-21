using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Missum.App.Services;

/// <summary>
/// The requests a page has open while it is searched: content loaded on scrolling (fetch, XHR, scripts and modules,
/// frames) only counts as there once they are done. Pictures, media, fonts and styles carry no text and are left out,
/// and so are long-lived connections (WebSocket, EventSource, a request open for seconds).
/// </summary>
internal sealed class ComputerNetworkActivity : IAsyncDisposable
{
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
    {
        "Image", "Media", "Font", "Stylesheet", "WebSocket", "EventSource", "Ping", "CSPViolationReport", "Manifest",
        "TextTrack", "Prefetch", "SignedExchange",
    };

    internal static readonly TimeSpan LongLived = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private readonly ComputerCdpConnection _page;
    private readonly ConcurrentDictionary<string, long> _open = new(StringComparer.Ordinal);

    private ComputerNetworkActivity(ComputerCdpConnection page) => _page = page;

    public static async Task<ComputerNetworkActivity> StartAsync(ComputerCdpConnection page, CancellationToken token)
    {
        var activity = new ComputerNetworkActivity(page);
        page.EventReceived += activity.OnEvent;
        try
        {
            // No response bodies are kept: only whether a request is still running matters.
            await page.SendAsync("Network.enable", new { maxTotalBufferSize = 0, maxResourceBufferSize = 0 }, CommandTimeout, token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            // Without network events the search still waits for the page itself to settle.
        }
        return activity;
    }

    /// <summary>True while a short-lived request of the page is still running.</summary>
    public bool Busy
    {
        get
        {
            var now = Stopwatch.GetTimestamp();
            return _open.Values.Any(started => Stopwatch.GetElapsedTime(started, now) < LongLived);
        }
    }

    private void OnEvent(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("requestId", out var id) || id.GetString() is not { } request)
            return;
        switch (method)
        {
            case "Network.requestWillBeSent":
                var type = parameters.TryGetProperty("type", out var kind) ? kind.GetString() : null;
                if (type is null || !Ignored.Contains(type)) _open[request] = Stopwatch.GetTimestamp();
                break;
            case "Network.loadingFinished" or "Network.loadingFailed":
                _open.TryRemove(request, out _);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _page.EventReceived -= OnEvent;
        try
        {
            if (_page.IsOpen) await _page.SendAsync("Network.disable", null, CommandTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException) { }
    }
}
