using System.Text.Json;
using Microsoft.UI.Xaml;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_LEANNET=&lt;project folder&gt;: opens the fixed "Lean" tab of Claude Science for that project,
/// waits for the proof web, hovers a proof and selects the root. Writes leannet-*.png and
/// native-leannet-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    // Smoke runs show a project folder without a real science session behind it.
    private string? _leanSmokeWorkspace;

    private string LeanWorkspace() => _leanSmokeWorkspace ?? S(_snapshot, "workspacePath");

    private async Task VerifyLeanNetSmokeAsync(string project)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Lean-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        if (!Directory.Exists(project)) throw new DirectoryNotFoundException(project);
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?> { ["project"] = project };
        await NavigateAsync("mode.switch", new { chatMode = "claudescience" });
        await Task.Delay(800);

        var previousOwner = _session;
        var previousMode = _mode;
        try
        {
            _session = Guid.NewGuid(); _mode = "claudescience";
            _leanSmokeWorkspace = project;
            RenderSessionTabs();
            checks["tabShown"] = _leanTabButton is not null && SessionTabsPanel.Children.Contains(_leanTabButton);
            OpenLeanView();
            await WaitForPublicationSmokeAsync(() => _leanView is { IsReady: true, DeliveredNet: not null },
                "Das Lean-Beweisnetz wurde nicht angezeigt.");
            var net = JsonDocument.Parse(_leanView!.DeliveredNet!).RootElement;
            var nodes = net.GetProperty("nodes").EnumerateArray().ToArray();
            report["nodes"] = nodes.Length;
            report["branches"] = net.GetProperty("branches").EnumerateArray().Select(branch => branch.GetProperty("id").GetString()).ToArray();
            report["rings"] = net.GetProperty("rings").EnumerateArray().Select(ring => ring.GetProperty("label").GetString()).ToArray();
            report["status"] = nodes.GroupBy(node => node.GetProperty("status").GetString()).ToDictionary(group => group.Key ?? "", group => group.Count());
            checks["webHasProofs"] = nodes.Length > 0;
            checks["fullWidth"] = BodyGrid.Visibility == Visibility.Collapsed && _leanHost.Visibility == Visibility.Visible;
            // Let the spinning animation finish before the first picture.
            await Task.Delay(3200);
            report["web"] = await CaptureWindowAsync("leannet-1-web.png");

            var hovered = await _leanView.EvaluateForSmokeAsync("""
                (function(){var nodes=[].slice.call(document.querySelectorAll('.node'));
                var g=nodes[Math.floor(nodes.length*0.6)]||nodes[0];if(!g)return '';var r=g.getBoundingClientRect();
                g.dispatchEvent(new MouseEvent('mousemove',{bubbles:true,clientX:r.left+r.width/2,clientY:r.top+r.height/2}));
                return g.getAttribute('data-id');})()
                """);
            await Task.Delay(500);
            report["hovered"] = hovered;
            checks["hoverTip"] = await _leanView.EvaluateForSmokeAsync(
                "(function(){var t=document.getElementById('tip');return !!t&&t.classList.contains('on')&&t.textContent.length>0;})()") == "true";
            report["hover"] = await CaptureWindowAsync("leannet-2-hover.png");

            var root = nodes.FirstOrDefault(node => node.GetProperty("root").GetBoolean());
            if (root.ValueKind == JsonValueKind.Object)
            {
                await _leanView.EvaluateForSmokeAsync("(function(){document.querySelectorAll('.node').forEach(function(g){g.dispatchEvent(new MouseEvent('mouseleave'));});})()");
                // The page keeps its functions private; select the root the way a user does, with a click.
                await _leanView.EvaluateForSmokeAsync("(function(){var g=document.querySelector('.node[data-id=\"'+"
                    + JsonSerializer.Serialize(root.GetProperty("id").GetString()) + "+'\"]');if(g)g.dispatchEvent(new MouseEvent('click',{bubbles:true}));})()");
                report["selected"] = root.GetProperty("id").GetString();
                await Task.Delay(700);
                checks["panelOpen"] = await _leanView.EvaluateForSmokeAsync(
                    "(function(){var p=document.getElementById('panel');return !!p&&p.classList.contains('on');})()") == "true";
                report["panel"] = await CaptureWindowAsync("leannet-3-panel.png");
            }
            else checks["rootPresent"] = false;
        }
        finally
        {
            HideLeanView();
            _leanSmokeWorkspace = null;
            _session = previousOwner; _mode = previousMode;
            ShowChatView(); RenderSessionTabs();
        }
        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-leannet-validation.json"),
            JsonSerializer.Serialize(report, Missum.App.Services.Meetings.MeetingJson.Indented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Lean-Smoke fehlgeschlagen: " + string.Join(", ", failed));
    }
}
