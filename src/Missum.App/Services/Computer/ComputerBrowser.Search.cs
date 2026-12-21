using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.App.Services;

/// <summary>A search on a web page: what was found (result.found) and whether the page now shows the find.</summary>
internal sealed record ComputerWebSearch(JsonObject Result, bool Moved, bool Loaded);

internal sealed partial class ComputerBrowser
{
    /// <summary>Longest time a search may scroll through one page.</summary>
    internal static readonly TimeSpan SweepTime = TimeSpan.FromSeconds(12);

    /// <summary>Most scroll steps of one search (over all scroll areas of the page).</summary>
    internal const int SweepSteps = 80;

    private static readonly TimeSpan StepTime = TimeSpan.FromSeconds(2.5);

    /// <summary>Milliseconds without a change after which a page counts as settled.</summary>
    private const int QuietMilliseconds = 80;

    private sealed record SweepReport(bool Found, bool Capped, int Steps, bool Loaded, bool Grew, int Reached);

    private sealed record SweepProbe(bool Found, int Top, int Height, int Client);

    /// <summary>
    /// Finds a text on the page wherever and however the page loads it. First a look without scrolling (the text, the
    /// labels of controls, hidden parts, shadow roots and same-origin frames). Only when the text is not visible, the
    /// page and its large scroll areas are scrolled through like a person would (wheel, then plain scrolling), waiting
    /// at every step until the page is quiet (no running requests, no changes) so that content it loads on scrolling
    /// appears; the pass stops at the first find. Without a find the page goes back to where it was and the result
    /// says how much was searched. A page searched completely once is not scrolled through again.
    /// </summary>
    private static async Task<ComputerWebSearch> LocateAsync(Tab tab, string text, int maxText, CancellationToken token)
    {
        var page = tab.Page!;
        var want = JsonSerializer.Serialize(text);
        var options = JsonSerializer.Serialize(new { @base = tab.NextId, maxText });
        var result = await SearchAsync(page, want, options, token).ConfigureAwait(false);
        if (!NeedsSweep(result)) return Finish(result, text, null, alreadySwept: false);
        var swept = await EvaluateAsync(page, ComputerPageScripts.Library + "window.__missumLib.swept()", token).ConfigureAwait(false);
        if (swept.ValueKind == JsonValueKind.True) return Finish(result, text, null, alreadySwept: true);
        var sweep = await SweepAsync(page, want, token).ConfigureAwait(false);
        result = await SearchAsync(page, want, options, token).ConfigureAwait(false);
        return Finish(result, text, sweep, alreadySwept: false);
    }

    private static async Task<JsonObject> SearchAsync(ComputerCdpConnection page, string want, string options, CancellationToken token)
    {
        var value = await EvaluateAsync(page, ComputerPageScripts.Library + $"window.__missumLib.search({want}, {options})", token)
            .ConfigureAwait(false);
        return value.ValueKind == JsonValueKind.Object ? JsonNode.Parse(value.GetRawText())!.AsObject() : new JsonObject { ["found"] = "none" };
    }

    /// <summary>Scrolling can only help when the text is not visible and no control shows a hidden find.</summary>
    private static bool NeedsSweep(JsonObject result) => Found(result) switch
    {
        "exact" => false,
        "hidden" => result["hits"] is not JsonArray hits || !hits.Any(hit => hit?["revealBy"] is not null || hit?["reveal"] is not null),
        _ => true,
    };

    private static string Found(JsonObject result) => result["found"]?.GetValue<string>() ?? "none";

    /// <summary>The search result as the model reads it: the query, what was found and what the search did for it.</summary>
    private static ComputerWebSearch Finish(JsonObject result, string text, SweepReport? sweep, bool alreadySwept)
    {
        var found = Found(result);
        var ordered = new JsonObject { ["query"] = text };
        foreach (var (key, value) in result.ToList())
        {
            result.Remove(key);
            ordered[key] = value;
        }
        var moved = sweep is { Found: true } && found == "exact";
        var loaded = sweep is { Loaded: true };
        if (moved) ordered["loaded"] = loaded ? "Beim Durchsuchen nachgeladen; zur Fundstelle gescrollt." : "Zur Fundstelle gescrollt.";
        else if (found == "none")
            ordered["note"] = sweep is { Capped: true }
                ? sweep.Grew
                    ? FormattableString.Invariant($"„{text}“ nicht gefunden. Die Seite lädt beim Scrollen immer weiter nach; durchsucht bis {sweep.Reached} px.")
                    : FormattableString.Invariant($"„{text}“ bis {sweep.Reached} px nicht gefunden (Suchzeit erreicht).")
                : "„" + text + "“ steht nicht auf der Seite (ganz durchsucht" + (loaded ? ", beim Scrollen nachgeladene Bereiche eingeschlossen"
                    : alreadySwept ? ", nachgeladene Bereiche eingeschlossen" : "") + ").";
        else if (found == "words")
            ordered["note"] = "Den Text gibt es so nicht; alle Wörter stehen in diesem Abschnitt.";
        else if (found == "hidden")
            ordered["note"] = "Der Text steht in einem verborgenen Bereich: revealBy anklicken (reveal scroll: computer.act scroll mit text).";
        if (ordered["frames"]?.GetValue<int>() is { } frames and > 0)
            ordered["frames"] = frames.ToString(CultureInfo.InvariantCulture)
                + (frames == 1 ? " eingebetteter Rahmen einer fremden Seite wurde" : " eingebettete Rahmen fremder Seiten wurden") + " nicht durchsucht.";
        return new(ordered, moved, loaded);
    }

    /// <summary>
    /// Scrolls the page (down from where it is, then from the top back to there) and each large scroll area of it
    /// through, a screen at a time, until the text is visible. The page is brought to the front first: a page in the
    /// background neither loads on scrolling nor takes the wheel.
    /// </summary>
    private static async Task<SweepReport> SweepAsync(ComputerCdpConnection page, string want, CancellationToken token)
    {
        var start = await EvaluateAsync(page, ComputerPageScripts.Library + "window.__missumLib.sweepStart()", token).ConfigureAwait(false);
        if (!start.GetProperty("visible").GetBoolean())
            await page.SendAsync("Page.bringToFront", null, CommandTimeout, token).ConfigureAwait(false);
        var centerX = start.GetProperty("width").GetDouble() / 2;
        var centerY = start.GetProperty("height").GetDouble() / 2;
        var scrollers = start.GetProperty("scrollers").EnumerateArray()
            .Select(static at => (Top: (int)at[0].GetDouble(), Height: (int)at[1].GetDouble(), Client: (int)at[2].GetDouble())).ToArray();
        var watch = Stopwatch.StartNew();
        var steps = 0;
        var found = false;
        var capped = false;
        var useWheel = true;
        var reached = scrollers.Length > 0 ? scrollers[0].Top + scrollers[0].Client : 0;
        await using (var network = await ComputerNetworkActivity.StartAsync(page, token).ConfigureAwait(false))
        {
            for (var k = 0; k < scrollers.Length && !found && !capped; k++)
            {
                var origin = scrollers[k].Top;
                // Down from where it is to the end; then, when it did not start at the top, from the top back to there.
                foreach (var fromTop in origin > 0 ? new[] { false, true } : [false])
                {
                    if (fromTop)
                    {
                        await EvaluateAsync(page, ComputerPageScripts.Library + FormattableString.Invariant($"window.__missumLib.scrollStep({k}, 0)"), token)
                            .ConfigureAwait(false);
                        if ((await SettleAsync(page, network, want, k, token).ConfigureAwait(false)).Found) { found = true; break; }
                    }
                    while (true)
                    {
                        if (watch.Elapsed > SweepTime || steps >= SweepSteps) { capped = true; break; }
                        steps++;
                        var before = await PositionAsync(page, k, token).ConfigureAwait(false);
                        var wheel = k == 0 && useWheel;
                        if (wheel)
                            await page.SendAsync("Input.dispatchMouseEvent", new
                            {
                                type = "mouseWheel", x = centerX, y = centerY, deltaX = 0,
                                deltaY = Math.Max(100, (int)(before.Client * 0.85)),
                            }, CommandTimeout, token).ConfigureAwait(false);
                        else await StepAsync(page, k, token).ConfigureAwait(false);
                        var probe = await SettleAsync(page, network, want, k, token).ConfigureAwait(false);
                        if (probe.Found) { found = true; break; }
                        if (wheel && probe.Top == before.Top)
                        {
                            // Something under the pointer takes the wheel (a map, a code box): plain scrolling instead.
                            await StepAsync(page, k, token).ConfigureAwait(false);
                            probe = await SettleAsync(page, network, want, k, token).ConfigureAwait(false);
                            if (probe.Found) { found = true; break; }
                            if (probe.Top != before.Top) useWheel = false;
                        }
                        if (k == 0) reached = Math.Max(reached, probe.Top + probe.Client);
                        if (probe.Top <= before.Top) break; // The end, after the page had its chance to load more.
                        if (fromTop && probe.Top >= origin) break;
                    }
                    if (found || capped) break;
                }
            }
        }
        var end = await EvaluateAsync(page, ComputerPageScripts.Library + $"window.__missumLib.sweepEnd({(found ? "false" : "true")}, {(capped ? "false" : "true")})", token)
            .ConfigureAwait(false);
        var height = end.GetProperty("height").GetDouble();
        return new(found, capped, steps, end.GetProperty("added").GetInt32() > 0,
            scrollers.Length > 0 && height > scrollers[0].Height * 1.2, reached);
    }

    private static Task<JsonElement> StepAsync(ComputerCdpConnection page, int scroller, CancellationToken token) =>
        EvaluateAsync(page, ComputerPageScripts.Library + FormattableString.Invariant($"window.__missumLib.scrollStep({scroller}, null)"), token);

    private static async Task<SweepProbe> PositionAsync(ComputerCdpConnection page, int scroller, CancellationToken token)
    {
        var at = await EvaluateAsync(page, ComputerPageScripts.Library + FormattableString.Invariant($"window.__missumLib.at({scroller})"), token)
            .ConfigureAwait(false);
        return at.ValueKind == JsonValueKind.Array
            ? new(false, (int)at[0].GetDouble(), (int)at[1].GetDouble(), (int)at[2].GetDouble())
            : new(false, 0, 0, 0);
    }

    /// <summary>
    /// Waits until the page stands still, has changed nothing for a moment and has no request running (content that
    /// arrives over the network counts once it is there), at most a few seconds; then checks for the text.
    /// </summary>
    private static async Task<SweepProbe> SettleAsync(ComputerCdpConnection page, ComputerNetworkActivity network, string want, int scroller,
        CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var probe = await EvaluateAsync(page, ComputerPageScripts.Library
                + FormattableString.Invariant($"window.__missumLib.settle({want}, {QuietMilliseconds}, 1200)"), token).ConfigureAwait(false);
            var found = probe.GetProperty("found").GetBoolean();
            var at = probe.GetProperty("at")[scroller];
            if (found || !network.Busy || watch.Elapsed > StepTime)
                return new(found, (int)at[0].GetDouble(), (int)at[1].GetDouble(), (int)at[2].GetDouble());
            while (network.Busy && watch.Elapsed < StepTime) await Task.Delay(50, token).ConfigureAwait(false);
        }
    }

    /// <summary>scroll with text: jumps to the text (found like a search), opens hidden="until-found" the way find-in-page does.</summary>
    private static async Task<(bool, string)> ScrollToTextAsync(Tab tab, string text, CancellationToken token)
    {
        var page = tab.Page!;
        var search = await LocateAsync(tab, text, DefaultTextCharacters, token).ConfigureAwait(false);
        var result = search.Result;
        var loaded = search.Loaded ? " (beim Durchsuchen nachgeladen)" : "";
        async Task<bool> JumpAsync() => (await EvaluateAsync(page, ComputerPageScripts.Library + "window.__missumLib.scrollToHit(0, 'start')", token)
            .ConfigureAwait(false)).ValueKind == JsonValueKind.True;
        switch (Found(result))
        {
            case "exact":
                return await JumpAsync().ConfigureAwait(false)
                    ? (true, "Zur Textstelle „" + text + "“ gescrollt" + loaded)
                    : (false, "Die Textstelle „" + text + "“ ist nicht mehr auf der Seite.");
            case "hidden":
            {
                var hit = result["hits"]?[0];
                if (hit?["reveal"] is not null
                    && (await EvaluateAsync(page, ComputerPageScripts.Library + "window.__missumLib.reveal(0)", token).ConfigureAwait(false)).ValueKind == JsonValueKind.True)
                {
                    await Task.Delay(100, token).ConfigureAwait(false);
                    await JumpAsync().ConfigureAwait(false);
                    return (true, "Den verborgenen Text „" + text + "“ aufgedeckt und hingescrollt");
                }
                return hit?["revealBy"] is JsonObject by
                    ? (false, $"Der Text „{text}“ steht in einem verborgenen Bereich; zuerst Element {by["i"]} („{by["text"]?.GetValue<string>()}“) anklicken.")
                    : (false, $"Der Text „{text}“ steht in einem verborgenen Bereich der Seite.");
            }
            case "words":
                await JumpAsync().ConfigureAwait(false);
                return (true, $"„{text}“ steht so nicht auf der Seite; zum Abschnitt „{result["section"]?.GetValue<string>() ?? ""}“ gescrollt, in dem alle Wörter stehen.");
            default:
                return (false, result["note"]?.GetValue<string>() ?? "Den Text „" + text + "“ gibt es auf der Seite nicht.");
        }
    }
}
