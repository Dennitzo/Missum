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
            await _leanView.EvaluateForSmokeAsync("(function(){document.querySelectorAll('.node').forEach(function(g){g.dispatchEvent(new MouseEvent('mouseleave'));});})()");

            // "Kap. x": hover shows only that chapter's proofs for the moment, a click keeps it, a second click ends it.
            const string chapterState = """
                (function(){var nodes=[].slice.call(document.querySelectorAll('.node'));
                var lit=nodes.filter(function(g){return !g.classList.contains('fade');}).map(function(g){return g.getAttribute('data-id');});
                return JSON.stringify({lit:lit.length,all:nodes.length,on:[].slice.call(document.querySelectorAll('.ringlabel.on')).map(function(x){return x.textContent;})});})()
                """;
            // The page returns a JSON string; WebView2 encodes it once more.
            static JsonElement? State(string? result) => result is { Length: > 2 } && JsonSerializer.Deserialize<string>(result) is { } inner
                ? JsonDocument.Parse(inner).RootElement : null;
            int Count(string? json, string name) => State(json) is { } state ? state.GetProperty(name).GetInt32() : -1;
            var ringCounts = nodes.Where(node => !node.GetProperty("root").GetBoolean()).GroupBy(node => node.GetProperty("ring").GetInt32())
                .ToDictionary(group => group.Key, group => group.Count());
            var roots = nodes.Count(node => node.GetProperty("root").GetBoolean());
            var chapter = ringCounts.Where(pair => pair.Key >= 0 && pair.Value < nodes.Length - roots).OrderByDescending(pair => pair.Value).Select(pair => (int?)pair.Key).FirstOrDefault();
            if (chapter is { } ring)
            {
                var label = "document.querySelector('.ringlabel[data-ring=\"" + ring + "\"]')";
                await _leanView.EvaluateForSmokeAsync("(function(){var x=" + label + ";var r=x.getBoundingClientRect();x.dispatchEvent(new MouseEvent('mousemove',{bubbles:true,clientX:r.left+2,clientY:r.top+2}));})()");
                await Task.Delay(400);
                var hoverState = await _leanView.EvaluateForSmokeAsync(chapterState);
                report["chapterHover"] = hoverState;
                checks["chapterHoverShowsOnlyChapter"] = Count(hoverState, "lit") == ringCounts[ring] + roots;
                await _leanView.EvaluateForSmokeAsync("(function(){" + label + ".dispatchEvent(new MouseEvent('mouseleave'));})()");
                await Task.Delay(300);
                checks["chapterHoverIsTemporary"] = Count(await _leanView.EvaluateForSmokeAsync(chapterState), "lit") == nodes.Length;
                await _leanView.EvaluateForSmokeAsync("(function(){var x=" + label + ";x.dispatchEvent(new MouseEvent('click',{bubbles:true}));x.dispatchEvent(new MouseEvent('mouseleave'));})()");
                await Task.Delay(300);
                checks["chapterClickPersists"] = Count(await _leanView.EvaluateForSmokeAsync(chapterState), "lit") == ringCounts[ring] + roots;
                await Task.Delay(900);
                report["chapterPicture"] = await CaptureWindowAsync("leannet-4-chapter.png");
                await _leanView.EvaluateForSmokeAsync("(function(){" + label + ".dispatchEvent(new MouseEvent('click',{bubbles:true}));})()");
                await Task.Delay(300);
                checks["chapterSecondClickClears"] = Count(await _leanView.EvaluateForSmokeAsync(chapterState), "lit") == nodes.Length;
            }
            else report["chapterHover"] = "nur ein Kapitel – übersprungen";

            // Zooming in keeps the proof headings at one size on screen, so they separate instead of overlapping.
            const string labelState = """
                (function(){var r=[].slice.call(document.querySelectorAll('.nlabel')).filter(function(x){return x.style.display!=='none';}).map(function(x){return x.getBoundingClientRect();})
                .filter(function(b){return b.width>0&&b.right>0&&b.bottom>0&&b.left<innerWidth&&b.top<innerHeight;});
                var overlaps=0;for(var i=0;i<r.length;i++)for(var j=i+1;j<r.length;j++){var a=r[i],b=r[j];if(a.left<b.right-1&&b.left<a.right-1&&a.top<b.bottom-1&&b.top<a.bottom-1)overlaps++;}
                var hs=r.map(function(b){return b.height;}).sort(function(a,b){return a-b;});
                return JSON.stringify({shown:r.length,overlaps:overlaps,height:hs.length?hs[hs.length>>1]:0});})()
                """;
            async Task<string?> ZoomTo(int steps)
            {
                await _leanView.EvaluateForSmokeAsync("(function(){document.getElementById('reset').click();var s=document.getElementById('stage');for(var i=0;i<"
                    + steps + ";i++)s.dispatchEvent(new WheelEvent('wheel',{deltaY:-100,clientX:innerWidth/2,clientY:innerHeight/2,bubbles:true,cancelable:true}));})()");
                await Task.Delay(400);
                return await _leanView.EvaluateForSmokeAsync(labelState);
            }
            var middle = await ZoomTo(4);
            var close = await ZoomTo(12);
            report["labelsAt1.6"] = middle;
            report["labelsAt3.9"] = close;
            report["zoomedLabels"] = await CaptureWindowAsync("leannet-5-zoomed.png");
            double Height(string? json) => State(json) is { } state ? state.GetProperty("height").GetDouble() : 0;
            checks["zoomedLabelsDoNotOverlap"] = Count(middle, "overlaps") == 0 && Count(close, "overlaps") == 0;
            checks["zoomedLabelsKeepScreenSize"] = Height(middle) > 0 && Math.Abs(Height(close) - Height(middle)) <= 2;
            await _leanView.EvaluateForSmokeAsync("document.getElementById('reset').click()");
            await Task.Delay(300);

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
