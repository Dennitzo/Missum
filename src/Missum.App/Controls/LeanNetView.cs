using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Missum.App.Controls;

/// <summary>Colors of the Lean web, taken from Missum's background, accent and text.</summary>
internal sealed record LeanNetPalette(string Background, string Accent, string Text, string Muted, string Panel, string PanelLine,
    string Line, bool Dark, bool English, string Verified, string Open, string Failed);

/// <summary>
/// The interactive Lean proof web of a Claude Science project: a sandboxed WebView2 page that draws the
/// spider web and receives each new snapshot as a message, so zoom, selection and hover survive updates.
/// </summary>
internal sealed partial class LeanNetView : Grid
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string? _html;
    private WebView2? _browser;
    private CoreWebView2? _core;
    private bool _initializing;
    private string? _pendingNet;
    private LeanNetPalette? _palette;
    private string? _projectRoot;

    public LeanNetView()
    {
        AutomationProperties.SetName(this, "Lean-Beweisnetz");
    }

    /// <summary>The page reported that it is ready and the latest snapshot has been delivered.</summary>
    public bool IsReady { get; private set; }

    public string? DeliveredNet { get; private set; }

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

    public void SetNet(string json, string projectRoot)
    {
        _projectRoot = projectRoot;
        _pendingNet = json;
        if (IsReady) PostNet();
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
                PostPalette();
                if (_pendingNet is not null) PostNet();
                break;
            case "open" or "reveal" when root.TryGetProperty("path", out var path) && ResolveProjectFile(path.GetString()) is { } file:
                if (type == "open") Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                else Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + file + "\"") { UseShellExecute = false });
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
        _core.PostWebMessageAsJson("{\"type\":\"net\",\"data\":" + _pendingNet + "}");
        DeliveredNet = _pendingNet;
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
