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
            var clock = System.Diagnostics.Stopwatch.StartNew();
            OpenLeanView();
            await WaitForPublicationSmokeAsync(() => _leanView is { IsReady: true, DeliveredNet: not null },
                "Das Lean-Beweisnetz wurde nicht angezeigt.");
            report["firstWebAfterMs"] = clock.ElapsedMilliseconds;
            // The web grows while it is read, like "Netz spinnen": every web shown until the last is still loading,
            // has at least as many proofs as the one before, and the page has drawn proofs before reading ends.
            var growing = new List<object>();
            string? seen = null;
            var growthOk = true;
            var previousCount = 0;
            var drawnWhileReading = 0;
            while (clock.Elapsed < TimeSpan.FromMinutes(4))
            {
                var current = _leanView!.DeliveredNet;
                if (current is not null && !ReferenceEquals(current, seen))
                {
                    seen = current;
                    var outline = JsonDocument.Parse(current).RootElement;
                    var loading = outline.TryGetProperty("loading", out var flag) && flag.GetBoolean();
                    var count = outline.GetProperty("nodes").GetArrayLength();
                    growing.Add(new { atMs = clock.ElapsedMilliseconds, nodes = count, loading });
                    if (loading && count < previousCount) growthOk = false;
                    previousCount = count;
                    if (!loading) break;
                    if (int.TryParse(await _leanView.EvaluateForSmokeAsync("document.querySelectorAll('.node').length"), out var drawn))
                        drawnWhileReading = Math.Max(drawnWhileReading, drawn);
                }
                await Task.Delay(40);
            }
            report["growing"] = growing;
            report["drawnWhileReading"] = drawnWhileReading;
            checks["webGrowsWhileRead"] = growthOk && growing.Count >= 2 && drawnWhileReading > 0;
            checks["webFinishes"] = growing.Count > 0 && growing[^1].GetType().GetProperty("loading")!.GetValue(growing[^1]) is false;
            report["drawnAfterMs"] = clock.ElapsedMilliseconds;
            var net = JsonDocument.Parse(_leanView!.DeliveredNet!).RootElement;
            var nodes = net.GetProperty("nodes").EnumerateArray().ToArray();
            // The web is drawn in slices and the details follow in portions; nothing may be missing at the end.
            report["outlineBytes"] = _leanView.DeliveredNet!.Length;
            report["draw"] = await _leanView.EvaluateForSmokeAsync("document.documentElement.getAttribute('data-draw')");
            checks["allProofsDrawn"] = await _leanView.EvaluateForSmokeAsync("document.querySelectorAll('.node').length") == nodes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            checks["allThreadsDrawn"] = await _leanView.EvaluateForSmokeAsync("document.querySelectorAll('.edge').length")
                == net.GetProperty("edges").GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture);
            await WaitForPublicationSmokeAsync(() => _leanView.DetailsDelivered, "Die Details des Lean-Beweisnetzes kamen nicht an.");
            report["detailsAfterMs"] = clock.ElapsedMilliseconds;
            report["nodes"] = nodes.Length;
            report["branches"] = net.GetProperty("branches").EnumerateArray().Select(branch => branch.GetProperty("id").GetString()).ToArray();
            report["rings"] = net.GetProperty("rings").EnumerateArray().Select(ring => ring.GetProperty("label").GetString()).ToArray();
            report["status"] = nodes.GroupBy(node => node.GetProperty("status").GetString()).ToDictionary(group => group.Key ?? "", group => group.Count());
            checks["webHasProofs"] = nodes.Length > 0;
            checks["fullWidth"] = BodyGrid.Visibility == Visibility.Collapsed && _leanHost.Visibility == Visibility.Visible;
            // The right sidebar stays open on the Lean tab and shows the web's own panel instead of the outputs.
            checks["sidebarShowsLeanPanel"] = Inspector.Visibility == Visibility.Visible && _leanPanel is { Visibility: Visibility.Visible }
                && InspectorScroll.Visibility == Visibility.Collapsed && _leanOverview is { Visibility: Visibility.Visible };
            checks["sidebarHasHeadingAndStatus"] = _leanHeading is { Text.Length: > 0 } && _leanStatus is { Children.Count: > 0 } && _leanLegend is { Children.Count: 10 };
            checks["webHasNoOverlays"] = await _leanView.EvaluateForSmokeAsync(
                "(function(){return document.querySelectorAll('#top,#title,#tools,#legend,#hint,#panel,input,button').length===0&&[].slice.call(document.body.children).filter(function(e){return e.tagName==='DIV'&&e.id!=='stage'&&getComputedStyle(e).display!=='none'&&getComputedStyle(e).opacity!=='0';}).length===0;})()") == "true";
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

            // Only chapters are labelled permanently. A proof is named while it is pointed at, selected or found by the search.
            const string labelState = """
                (function(){var r=[].slice.call(document.querySelectorAll('.nlabel')).filter(function(x){return x.style.display!=='none';}).map(function(x){return x.getBoundingClientRect();})
                .filter(function(b){return b.width>0&&b.right>0&&b.bottom>0&&b.left<innerWidth&&b.top<innerHeight;});
                var overlaps=0;for(var i=0;i<r.length;i++)for(var j=i+1;j<r.length;j++){var a=r[i],b=r[j];if(a.left<b.right-1&&b.left<a.right-1&&a.top<b.bottom-1&&b.top<a.bottom-1)overlaps++;}
                var hs=r.map(function(b){return b.height;}).sort(function(a,b){return a-b;});
                return JSON.stringify({shown:r.length,overlaps:overlaps,height:hs.length?hs[hs.length>>1]:0});})()
                """;
            // The web is static: wheel and dragging change nothing, and no proof is named on its own.
            ResetLeanPanel();
            await _leanView.EvaluateForSmokeAsync("""
                (function(){var s=document.getElementById('stage');
                for(var i=0;i<6;i++)s.dispatchEvent(new WheelEvent('wheel',{deltaY:-100,clientX:innerWidth/2,clientY:innerHeight/2,bubbles:true,cancelable:true}));
                s.dispatchEvent(new PointerEvent('pointerdown',{button:0,clientX:400,clientY:400,bubbles:true}));
                s.dispatchEvent(new PointerEvent('pointermove',{clientX:520,clientY:470,bubbles:true}));
                s.dispatchEvent(new PointerEvent('pointerup',{clientX:520,clientY:470,bubbles:true}));})()
                """);
            await Task.Delay(400);
            var still = await _leanView.EvaluateForSmokeAsync(labelState);
            report["labelsAtRest"] = still;
            report["static"] = await CaptureWindowAsync("leannet-5-static.png");
            double Height(string? json) => State(json) is { } state ? state.GetProperty("height").GetDouble() : 0;
            checks["webIsStatic"] = await _leanView.EvaluateForSmokeAsync("document.getElementById('view').getAttribute('transform')") == "null";
            checks["noProofNamesAtRest"] = Count(still, "shown") == 0;
            // The web fills the main area; no branch name at its rim may be cut off.
            var covered = await _leanView.EvaluateForSmokeAsync("""
                (function(){var out=0,box=document.getElementById('view').getBoundingClientRect();
                [].forEach.call(document.querySelectorAll('.blabel'),function(g){var b=g.getBoundingClientRect();if(b.left<0||b.top<0||b.right>innerWidth||b.bottom>innerHeight)out++;});
                return JSON.stringify({covered:0,outside:out,labels:document.querySelectorAll('.blabel').length,fill:Math.round(100*Math.max(box.width/innerWidth,box.height/innerHeight))});})()
                """);
            report["outerLabels"] = covered;
            checks["outerLabelsNotCovered"] = Count(covered, "outside") == 0;
            checks["webFillsTheMainArea"] = Count(covered, "fill") >= 94;
            checks["chapterLabelsStay"] = await _leanView.EvaluateForSmokeAsync("document.querySelectorAll('.ringlabel').length") == net.GetProperty("rings").GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture);
            await _leanView.EvaluateForSmokeAsync("(function(){var g=document.querySelector('.node:not(.root)')||document.querySelector('.node');var r=g.getBoundingClientRect();g.dispatchEvent(new MouseEvent('mousemove',{bubbles:true,clientX:r.left+2,clientY:r.top+2}));})()");
            await Task.Delay(400);
            var hoveredName = await _leanView.EvaluateForSmokeAsync(labelState);
            report["labelsOnHover"] = hoveredName;
            checks["hoverNamesTheProof"] = Count(hoveredName, "shown") == 1 && Height(hoveredName) > 0;
            await _leanView.EvaluateForSmokeAsync("(function(){document.querySelectorAll('.node').forEach(function(g){g.dispatchEvent(new MouseEvent('mouseleave'));});})()");
            // The search is typed into the sidebar; the web names the hits and the sidebar lists them.
            _leanSearch!.Text = nodes[^1].GetProperty("title").GetString() ?? "";
            await Task.Delay(400);
            var foundNames = await _leanView.EvaluateForSmokeAsync(labelState);
            report["labelsOnSearch"] = foundNames;
            report["searchNames"] = await CaptureWindowAsync("leannet-6-search.png");
            checks["searchNamesTheProofs"] = Count(foundNames, "shown") >= 1 && Count(foundNames, "overlaps") == 0;
            checks["sidebarListsHits"] = _leanHits is { Children.Count: >= 2 };
            ResetLeanPanel();
            checks["resetClearsSearch"] = _leanSearch.Text.Length == 0 && _leanHits is { Children.Count: 0 };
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
                // The details open in the sidebar, compact, with a way back; the web shows no panel of its own.
                checks["panelOpen"] = _leanSelected == root.GetProperty("id").GetString() && _leanDetail is { Visibility: Visibility.Visible }
                    && _leanOverview is { Visibility: Visibility.Collapsed } && _leanDetailBody is { Children.Count: >= 3 };
                report["panel"] = await CaptureWindowAsync("leannet-3-panel.png");
                if (_leanDetailBody?.Children.FirstOrDefault() is Microsoft.UI.Xaml.Controls.Button back
                    && Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(back)
                        .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke) is Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider invoke)
                {
                    invoke.Invoke();
                    await Task.Delay(500);
                    checks["backReturnsToOverview"] = _leanSelected is null && _leanOverview is { Visibility: Visibility.Visible } && _leanDetail is { Visibility: Visibility.Collapsed }
                        && await _leanView.EvaluateForSmokeAsync("document.querySelectorAll('.node.fade').length") == "0";
                    report["overview"] = await CaptureWindowAsync("leannet-7-overview.png");
                }
                else checks["backReturnsToOverview"] = false;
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
