using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Missum.Core.Research;

namespace Missum.App.Controls;

/// <summary>Colors of the Lean web, taken from Missum's background, accent and text.</summary>
internal sealed record LeanNetPalette(string Background, string Accent, string Text, string Muted, string Panel, string PanelLine,
    string Line, bool Dark, bool English, string Verified, string Open, string Failed);

/// <summary>
/// The interactive Lean proof web of a Claude Science project: a sandboxed WebView2 page that draws the
/// spider web and receives each new snapshot as a message, so zoom, selection and hover survive updates.
/// Nothing arrives in one piece: first the outline that draws the proofs (the page draws it over several frames),
/// then the details in small portions, and at once for a proof the user points at.
/// </summary>
internal sealed partial class LeanNetView : Grid
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string? _html;
    private WebView2? _browser;
    private CoreWebView2? _core;
    private bool _initializing;
    private LeanNetPayload? _pendingNet;
    private Dictionary<string, LeanNetNodeDetail> _details = new(StringComparer.Ordinal);
    // Detail revisions the page already holds; only changed ones are sent again.
    private readonly Dictionary<string, string> _pageRevisions = new(StringComparer.Ordinal);
    private int _sequence;
    private LeanNetPalette? _palette;
    private string? _projectRoot;

    public LeanNetView()
    {
        AutomationProperties.SetName(this, "Lean-Beweisnetz");
    }

    private const int DetailBatchCharacters = 48_000;
    private const int DetailBatchCount = 24;

    /// <summary>The page reported that it is ready.</summary>
    public bool IsReady { get; private set; }

    /// <summary>The outline of the latest web the page has finished drawing.</summary>
    public string? DeliveredNet { get; private set; }

    /// <summary>All details of the delivered web have reached the page.</summary>
    public bool DetailsDelivered { get; private set; }

    public bool HasNet => _pendingNet is not null;

    /// <summary>The proof selected in the web changed (null: nothing is selected).</summary>
    public event Action<string?>? SelectionChanged;

    public void Select(string id) => Post(new { type = "select", id });
    public void Deselect() => Post(new { type = "deselect" });
    public void SetQuery(string text) => Post(new { type = "query", text });
    public void SetFilter(string value) => Post(new { type = "filter", value });
    public void Spin() => Post(new { type = "spin" });
    public void ResetView() => Post(new { type = "reset" });

    private void Post(object message)
    {
        if (_core is null || !IsReady) return;
        _core.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    /// <summary>Opens a proof file of the project, or shows it in its folder.</summary>
    public void OpenProjectFile(string relative, bool reveal)
    {
        if (ResolveProjectFile(relative) is not { } file) return;
        if (reveal) Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + file + "\"") { UseShellExecute = false });
        else Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    public async Task EnsureAsync(LeanNetPalette palette)
    {
        _palette = palette;
        if (_core is not null) { PostPalette(); return; }
        if (_initializing) return;
        _initializing = true;
        try
        {
            var profile = Path.Combine(App.Current.DataDirectory, "WebView2", "LeanNet");
            Directory.CreateDirectory(profile);
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, profile, null);
            var browser = new WebView2 { DefaultBackgroundColor = ParseColor(palette.Background) };
            _browser = browser;
            Children.Add(browser);
            await browser.EnsureCoreWebView2Async(environment);
            _core = browser.CoreWebView2;
            Configure(_core);
            _core.NavigateToString(Html());
        }
        finally { _initializing = false; }
    }

    public void SetNet(LeanNetPayload net, string projectRoot)
    {
        _projectRoot = projectRoot;
        _pendingNet = net;
        _details = net.Details.ToDictionary(detail => detail.Id, StringComparer.Ordinal);
        // A proof that left the web, or whose detail changed, is sent again when it is needed.
        foreach (var id in _pageRevisions.Where(known => !_details.TryGetValue(known.Key, out var detail) || detail.Rev != known.Value).Select(known => known.Key).ToArray())
            _pageRevisions.Remove(id);
        _sequence++;
        DetailsDelivered = false;
        if (IsReady) PostNet();
    }

    /// <summary>Shown only until the first web arrives: how many files of the project have been read.</summary>
    public void SetLoading(int done, int total)
    {
        if (_core is null || !IsReady || _pendingNet is not null) return;
        // (Once the first proofs are drawn, the sidebar says how far reading is.)
        _core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "loading", done, total }, Json));
    }

    public void SetPalette(LeanNetPalette palette)
    {
        _palette = palette;
        if (_browser is not null) _browser.DefaultBackgroundColor = ParseColor(palette.Background);
        if (IsReady) PostPalette();
    }

    private void Configure(CoreWebView2 core)
    {
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsWebMessageEnabled = true;
        core.NavigationStarting += (_, args) => Guard(() =>
        {
            if (!args.Uri.StartsWith("data:", StringComparison.Ordinal) && !args.Uri.StartsWith("about:", StringComparison.Ordinal)) args.Cancel = true;
        });
        core.NewWindowRequested += (_, args) => Guard(() => args.Handled = true);
        core.PermissionRequested += (_, args) => Guard(() => args.State = CoreWebView2PermissionState.Deny);
        core.WebMessageReceived += (_, args) => Guard(() => OnMessage(args.WebMessageAsJson));
    }

    private void OnMessage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var type = root.TryGetProperty("type", out var value) ? value.GetString() : null;
        switch (type)
        {
            case "ready":
                IsReady = true;
                _pageRevisions.Clear();
                PostPalette();
                if (_pendingNet is not null) PostNet();
                break;
            case "rendered" when root.TryGetProperty("seq", out var drawn) && drawn.TryGetInt32(out var sequence) && sequence == _sequence && _pendingNet is not null:
                DeliveredNet = _pendingNet.Outline;
                _ = SendDetailsAsync(sequence);
                break;
            case "need" when root.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array:
                // The proof under the pointer or in the side panel does not wait for its turn.
                PostDetails(ids.EnumerateArray().Take(32).Where(id => id.ValueKind == JsonValueKind.String)
                    .Select(id => _details.GetValueOrDefault(id.GetString()!)).OfType<LeanNetNodeDetail>().ToArray());
                break;
            case "selected":
                SelectionChanged?.Invoke(root.TryGetProperty("id", out var selected) && selected.ValueKind == JsonValueKind.String ? selected.GetString() : null);
                break;
        }
    }

    /// <summary>Only .lean files inside the open project may be opened from the page.</summary>
    private string? ResolveProjectFile(string? relative)
    {
        if (_projectRoot is null || string.IsNullOrWhiteSpace(relative) || !relative.EndsWith(".lean", StringComparison.OrdinalIgnoreCase)
            || relative.Contains(':') || relative.Contains("..", StringComparison.Ordinal)) return null;
        var root = Path.GetFullPath(_projectRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    private void PostNet()
    {
        if (_core is null || _pendingNet is null) return;
        _core.PostWebMessageAsJson("{\"type\":\"net\",\"seq\":" + _sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"data\":" + _pendingNet.Outline + "}");
    }

    /// <summary>After the web is drawn, the remaining details follow in small portions with a pause between them.</summary>
    private async Task SendDetailsAsync(int sequence)
    {
        try
        {
            var net = _pendingNet;
            if (net is null) return;
            var batch = new List<LeanNetNodeDetail>();
            var size = 0;
            foreach (var detail in net.Details)
            {
                if (_pageRevisions.GetValueOrDefault(detail.Id) == detail.Rev) continue;
                batch.Add(detail);
                size += detail.Json.Length;
                if (size < DetailBatchCharacters && batch.Count < DetailBatchCount) continue;
                PostDetails(batch);
                batch.Clear();
                size = 0;
                await Task.Delay(12);
                // A newer web has its own run; a reloaded page starts again with its "rendered".
                if (sequence != _sequence || _core is null || !IsReady) return;
            }
            PostDetails(batch);
            DetailsDelivered = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Debug.WriteLine("Lean net: " + exception); }
    }

    private void PostDetails(IReadOnlyCollection<LeanNetNodeDetail> details)
    {
        if (_core is null || !IsReady || details.Count == 0) return;
        _core.PostWebMessageAsJson("{\"type\":\"details\",\"nodes\":[" + string.Join(',', details.Select(detail => detail.Json)) + "]}");
        foreach (var detail in details) _pageRevisions[detail.Id] = detail.Rev;
    }

    private void PostPalette()
    {
        if (_core is null || _palette is null || !IsReady) return;
        _core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "palette", palette = _palette }, Json));
    }

    internal async Task<string?> EvaluateForSmokeAsync(string script) => _core is null ? null : await _core.ExecuteScriptAsync(script);

    private static string Html()
    {
        if (_html is not null) return _html;
        using var stream = typeof(LeanNetView).Assembly.GetManifestResourceStream("Missum.App.LeanNet.html")
            ?? throw new InvalidOperationException("Die Lean-Netzansicht fehlt im App-Paket.");
        using var reader = new StreamReader(stream);
        return _html = reader.ReadToEnd();
    }

    private static Windows.UI.Color ParseColor(string css)
    {
        if (css.Length == 7 && css[0] == '#')
            return Windows.UI.Color.FromArgb(255, Convert.ToByte(css[1..3], 16), Convert.ToByte(css[3..5], 16), Convert.ToByte(css[5..7], 16));
        return Microsoft.UI.Colors.Black;
    }

    private static void Guard(Action action)
    {
        try { action(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Debug.WriteLine("Lean net: " + exception); }
    }
}
