using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.App.Services;

namespace Missum.Tests;

/// <summary>
/// Drives the real Missum browser (Chrome or Edge over the DevTools protocol) against a page served on loopback.
/// Runs only with MISSUM_LIVE_BROWSER_TEST=1 and MISSUM_COMPUTER_BROWSER_ROOT set to a temporary folder.
/// </summary>
public sealed class ComputerBrowserLiveTests
{
    private const string Page = """
        <!doctype html><html><head><title>Missum Testseite</title></head><body>
        <h1>Preisliste</h1><p>Basis kostet 10 Euro.</p><p id="s">Noch nicht geklickt</p>
        <button onclick="document.getElementById('s').textContent='Geklickt'">Markieren</button>
        <form action="/ergebnis" method="get"><input name="q" placeholder="Suchbegriff"><button type="submit">Suchen</button></form>
        <select id="farbe"><option>Rot</option><option>Blau</option></select>
        <a href="/zweite">Zur zweiten Seite</a> <a href="/neu" target="_blank">Neuer Tab</a>
        <button onclick="window.open('/neu')">Fenster öffnen</button>
        <div style="height:3000px"></div><p>Fußnote ganz unten: Premium kostet 99 Euro.</p>
        <h2>Gitter</h2><svg id="gitter" width="200" height="60" aria-label="Gitter"></svg>
        <script>
          // Like React: every click draws all cells anew (new nodes), the chosen ones yellow.
          const chosen = new Set();
          function draw() {
            const svg = document.getElementById('gitter'); svg.innerHTML = '';
            for (let c = 0; c < 4; c++) {
              const r = document.createElementNS('http://www.w3.org/2000/svg', 'rect');
              r.setAttribute('x', c * 50); r.setAttribute('y', 5); r.setAttribute('width', 40); r.setAttribute('height', 40);
              r.setAttribute('fill', chosen.has(c) ? '#fec700' : '#fff'); r.setAttribute('stroke', '#333'); r.setAttribute('data-cell', '0,' + c);
              r.style.cursor = 'pointer';
              r.addEventListener('click', () => { chosen.has(c) ? chosen.delete(c) : chosen.add(c); draw(); });
              svg.appendChild(r);
            }
          }
          draw();
        </script>
        </body></html>
        """;

    // Like a single-page app: a jump to #kapitel scrolls smoothly to the chapter a moment later.
    private const string SmoothPage = """
        <!doctype html><html><head><title>Kapitelseite</title></head><body>
        <h1>Anfang</h1><div style="height:6000px"></div>
        <section id="ziel"><h2>Kapitel Üben</h2><button onclick="this.textContent = 'Gezählt ' + (++window.n)">Zählen</button></section>
        <div style="height:3000px"></div>
        <script>
          window.n = 0;
          addEventListener('hashchange', () => setTimeout(() => document.getElementById('ziel').scrollIntoView({behavior: 'smooth'}), 600));
        </script>
        </body></html>
        """;

    // Every way a page builds content late: when it comes near the view (IntersectionObserver), on scroll events, over
    // the network once in view, in hidden tabs, closed details and hidden="until-found", in a shadow root, in a frame and
    // in a list that only keeps the rows in view (virtualized).
    private const string LazyPage = """
        <!doctype html><html><head><title>Nachladeseite</title><style>.platz{height:2200px}</style></head><body>
        <h1>Lernmodul</h1>
        <div role="tablist"><button role="tab" id="t1" aria-controls="p1">Erklärung</button>
          <button role="tab" id="t2" aria-controls="p2" onclick="p1.hidden = true; p2.hidden = false">Zweiter Reiter</button></div>
        <div role="tabpanel" id="p1" aria-labelledby="t1">Erster Reitertext</div>
        <div role="tabpanel" id="p2" aria-labelledby="t2" hidden>Geheimer Reitertext</div>
        <details><summary>Mehr Details</summary><p>Inhalt im Aufklapper</p></details>
        <div hidden="until-found" id="bis">Bis gefunden verborgen</div>
        <div class="platz"></div>
        <figure id="widget" style="min-height:120px"><figcaption>Ausprobieren</figcaption><div class="slot"></div></figure>
        <div class="platz"></div>
        <div id="alt" style="min-height:60px"></div>
        <div class="platz"></div>
        <section id="teil" style="min-height:60px"></section>
        <div class="platz"></div>
        <div id="wirt"></div>
        <iframe src="/rahmen" style="width:400px;height:90px"></iframe>
        <div id="liste" style="height:320px;overflow:auto;border:1px solid #999"><div id="innen" style="position:relative;height:4800px"></div></div>
        <button>Mehr laden</button>
        <script>
          new IntersectionObserver((entries, observer) => { if (!entries[0].isIntersecting) return; observer.disconnect();
            document.querySelector('#widget .slot').innerHTML = '<button onclick="this.textContent = \'Neue Figur\'">Andere Figur</button> <button>Prüfen</button>';
          }, { rootMargin: '200px' }).observe(widget);
          addEventListener('scroll', function late() { if (alt.getBoundingClientRect().top > innerHeight) return;
            removeEventListener('scroll', late); alt.innerHTML = '<p>Alter Scroll-Nachlader</p>'; });
          new IntersectionObserver((entries, observer) => { if (!entries[0].isIntersecting) return; observer.disconnect();
            fetch('/teil').then(r => r.text()).then(t => teil.innerHTML = t); }).observe(teil);
          wirt.attachShadow({ mode: 'open' }).innerHTML = '<button onclick="this.textContent = \'Schatten gedrückt\'">Schattenknopf</button>';
          const draw = () => { const first = Math.floor(liste.scrollTop / 30); let html = '';
            for (let k = Math.max(0, first - 3); k < Math.min(160, first + 14); k++) html += '<div style="position:absolute;top:' + k * 30 + 'px;height:30px">Zeile ' + k + '</div>';
            innen.innerHTML = html; };
          liste.addEventListener('scroll', draw); draw();
        </script>
        </body></html>
        """;

    // A feed that adds entries whenever the end comes near, without end.
    private const string FeedPage = """
        <!doctype html><html><head><title>Endlos</title></head><body><h1>Neuigkeiten</h1><div id="feed"></div><div id="ende"></div>
        <script>
          let n = 0; const more = () => { for (let k = 0; k < 25; k++) feed.insertAdjacentHTML('beforeend', '<p style="height:40px">Eintrag ' + (n++) + '</p>'); };
          more(); new IntersectionObserver(entries => { if (entries[0].isIntersecting) setTimeout(more, 50); }, { rootMargin: '300px' }).observe(ende);
        </script></body></html>
        """;

    [Fact]
    public async Task SearchFindsContentWhereverThePageLoadsIt()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_LIVE_BROWSER_TEST") != "1"
            || Environment.GetEnvironmentVariable("MISSUM_COMPUTER_BROWSER_ROOT") is not { Length: > 0 } root) return;
        var (server, prefix) = Serve(async path => path switch
        {
            "/teil" => await Task.Delay(400).ContinueWith(_ => "<h3>Nachgeladener Abschnitt</h3>"),
            "/rahmen" => "<html><body><button onclick=\"this.textContent = 'Rahmen gedrückt'\">Im Rahmen</button></body></html>",
            "/feed" => FeedPage,
            "/lazy" => LazyPage,
            _ => Page,
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var session = Guid.NewGuid();
        const string run = "run-lazy";
        var browser = new ComputerBrowser(root);
        try
        {
            async Task<(IReadOnlyList<ComputerWebStepResult> Steps, ComputerWebState State)> Act(params ComputerWebAction[] actions) =>
                await browser.ActAsync(session, run, actions, token);
            async Task<(JsonObject Search, ComputerWebState? State)> Query(string text) => await browser.QueryAsync(session, run, text, 3000, token);
            static string Json(JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions
                { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "";
            static int First(JsonObject search) => search["hits"]![0]!["i"]!.GetValue<int>();

            var (steps, _) = await Act(new ComputerWebAction("navigate", Url: prefix + "lazy"));
            Assert.True(steps[0].Success, steps[0].Message);

            // Built only near the view: the search scrolls to it, the page stays there and the find is clickable.
            var (search, state) = await Query("Andere Figur");
            Assert.True(search["found"]!.GetValue<string>() == "exact", Json(search));
            Assert.True(search["hits"]![0]!["section"]?.GetValue<string>() == "Ausprobieren", Json(search));
            Assert.Contains("Prüfen", Json(search["near"]));
            Assert.NotNull(state);
            Assert.Contains("Andere Figur", Json(state!.Content));
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: First(search)));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Contains("Neue Figur", Json(state.Content));

            // Built by a scroll listener, and fetched over the network once in view.
            (search, _) = await Query("Alter Scroll-Nachlader");
            Assert.True(search["found"]!.GetValue<string>() == "exact", Json(search));
            (search, _) = await Query("Nachgeladener Abschnitt");
            Assert.True(search["found"]!.GetValue<string>() == "exact", Json(search));

            // Hidden: a tab names the control that shows it; closed details their summary; until-found opens on scroll.
            (search, state) = await Query("Geheimer Reitertext");
            Assert.True(search["found"]!.GetValue<string>() == "hidden", Json(search));
            Assert.Equal("Zweiter Reiter", search["hits"]![0]!["revealBy"]!["text"]!.GetValue<string>());
            Assert.Null(state);
            (search, _) = await Query("Inhalt im Aufklapper");
            Assert.Equal("Mehr Details", search["hits"]![0]!["revealBy"]!["text"]!.GetValue<string>());
            (steps, _) = await Act(new ComputerWebAction("scroll", Text: "Geheimer Reitertext"));
            Assert.False(steps[0].Success);
            Assert.Contains("Zweiter Reiter", steps[0].Message);
            (steps, state) = await Act(new ComputerWebAction("scroll", Text: "Bis gefunden verborgen"));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Contains("Bis gefunden verborgen", Json(state.Content));

            // In a shadow root and in a frame: found and clicked by number.
            (search, _) = await Query("Schattenknopf");
            Assert.True(search["found"]!.GetValue<string>() == "exact", Json(search));
            (steps, _) = await Act(new ComputerWebAction("click", ElementIndex: First(search)));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Equal("exact", (await Query("Schatten gedrückt")).Search["found"]!.GetValue<string>());
            (search, _) = await Query("Im Rahmen");
            Assert.True(search["found"]!.GetValue<string>() == "exact", Json(search));
            (steps, _) = await Act(new ComputerWebAction("click", ElementIndex: First(search)));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Equal("exact", (await Query("Rahmen gedrückt")).Search["found"]!.GetValue<string>());

            // A row of a list that only keeps the rows in view.
            (search, state) = await Query("Zeile 131");
            Assert.True(search["found"]!.GetValue<string>() == "exact", Json(search));
            Assert.Contains("Zeile 131", Json(state?.Content));

            // Not on the page: said plainly, with what was searched and the button that loads more (not pressed).
            (search, state) = await Query("Gibt es nirgends");
            Assert.True(search["found"]!.GetValue<string>() == "none", Json(search));
            Assert.Contains("nicht auf der Seite", search["note"]!.GetValue<string>());
            Assert.Equal("Mehr laden", search["more"]![0]!["text"]!.GetValue<string>());
            Assert.Null(state);
            (steps, _) = await Act(new ComputerWebAction("scroll", Text: "Gibt es nirgends"));
            Assert.False(steps[0].Success);

            // Words that stand apart in one part of the page.
            (search, _) = await Query("Mehr Aufklapper");
            Assert.True(search["found"]!.GetValue<string>() is "words", Json(search));

            // A page searched completely once is not scrolled through again.
            (steps, _) = await Act(new ComputerWebAction("navigate", Url: prefix));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Equal("none", (await Query("Gibt es nicht")).Search["found"]!.GetValue<string>());
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal("none", (await Query("Auch nicht da")).Search["found"]!.GetValue<string>());
            Assert.True(watch.ElapsedMilliseconds < 800, watch.ElapsedMilliseconds + " ms");

            // A feed without end: the search stops and says so.
            (steps, _) = await Act(new ComputerWebAction("navigate", Url: prefix + "feed"));
            Assert.True(steps[0].Success, steps[0].Message);
            watch.Restart();
            (search, _) = await Query("Nie vorhanden");
            Assert.True(search["found"]!.GetValue<string>() == "none", Json(search));
            Assert.Contains("immer weiter", search["note"]!.GetValue<string>());
            Assert.True(watch.Elapsed < ComputerBrowser.SweepTime + TimeSpan.FromSeconds(4), watch.Elapsed.ToString());
        }
        finally
        {
            server.Stop();
            await browser.DisposeAsync();
            await CloseTestBrowserAsync(root);
        }
    }

    /// <summary>Serves the pages on a loopback port.</summary>
    private static (HttpListener Server, string Prefix) Serve(Func<string, Task<string>> page)
    {
        var server = new HttpListener();
        var prefix = $"http://127.0.0.1:{Random.Shared.Next(41000, 49000)}/";
        server.Prefixes.Add(prefix);
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    var bytes = Encoding.UTF8.GetBytes(await page(context.Request.Url!.AbsolutePath));
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                });
            }
        });
        return (server, prefix);
    }

    // A page like a lesson: a closed menu that only looks closed, a long outline, formulas and controls without text input.
    private const string LessonPage = """
        <!doctype html><html><head><title>Lektion</title><style>
          .menu { position: absolute; top: 40px; opacity: 0 } .falten { height: 0; overflow: hidden }
          .schublade { position: fixed; top: 0; left: 0; width: 100%; height: 600px; overflow: auto; transform: translateY(-105%) }
          .katex-mathml { position: absolute; clip: rect(1px,1px,1px,1px); width: 1px; height: 1px; overflow: hidden }
        </style></head><body>
        <div class="menu"><h2>Alle Themen</h2><p>Durchsuche diesen Blog</p></div><div class="falten"><h2>Archiv</h2><p>Alle Beiträge</p></div>
        <div class="schublade"><div style="height:900px"></div><p>Schublade zu</p></div>
        <h1>Flächen</h1><p>Sichtbarer Anfang</p>
        <p>Es gilt <span class="katex"><span class="katex-mathml"><math><semantics><mrow><mi>A</mi></mrow><annotation encoding="application/x-tex">A = \frac{a}{2}</annotation></semantics></math></span><span class="katex-html" aria-hidden="true"><span>A</span><span>=</span><span>a/2</span></span></span> immer.</p>
        <input id="r" type="range" min="0" max="10" step="1" value="2" aria-label="Seite"><output id="o">2</output>
        <input id="d" type="date" aria-label="Datum"><input id="n" readonly value="fest" aria-label="Gesperrt">
        <script>
          r.addEventListener('input', () => o.textContent = 'Seite ist ' + r.value);
          for (let k = 1; k <= 30; k++) document.body.insertAdjacentHTML('beforeend', '<h2>Abschnitt ' + k + '</h2><div style="height:900px"></div>');
        </script></body></html>
        """;

    [Fact]
    public async Task LessonPagesShowOnlyWhatIsVisibleAndTheirControlsReallyChange()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_LIVE_BROWSER_TEST") != "1"
            || Environment.GetEnvironmentVariable("MISSUM_COMPUTER_BROWSER_ROOT") is not { Length: > 0 } root) return;
        var (server, prefix) = Serve(_ => Task.FromResult(LessonPage));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var session = Guid.NewGuid();
        const string run = "run-lesson";
        var browser = new ComputerBrowser(root);
        try
        {
            async Task<(IReadOnlyList<ComputerWebStepResult> Steps, ComputerWebState State)> Act(params ComputerWebAction[] actions) =>
                await browser.ActAsync(session, run, actions, token);
            var (_, state) = await Act(new ComputerWebAction("navigate", Url: prefix));
            var text = state.Content["text"]!.GetValue<string>();
            Assert.Contains("Sichtbarer Anfang", text);
            Assert.Contains("Es gilt $A = \\frac{a}{2}$ immer.", text);
            Assert.DoesNotContain("Durchsuche", text);
            Assert.DoesNotContain("Alle Beiträge", text);
            Assert.DoesNotContain("Schublade", text);
            string[] Headings() => [.. state.Content["headings"]!.AsArray().Select(static item => item!["text"]!.GetValue<string>())];
            Assert.Equal(["Flächen", "Abschnitt 1"], Headings()[..2]);
            int Index(string label) => state.Content["elements"]!.AsArray().First(item => item!["text"]?.GetValue<string>() == label)!["i"]!.GetValue<int>();
            var (range, date, locked) = (Index("Seite"), Index("Datum"), Index("Gesperrt"));

            (var steps, state) = await Act(new ComputerWebAction("set_value", ElementIndex: range, Text: "7"));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Equal("Eingestellt: 7", steps[0].Message);
            Assert.Contains("Seite ist 7", state.Content.ToJsonString());
            (steps, _) = await Act(new ComputerWebAction("type", ElementIndex: range, Text: "50"));
            Assert.False(steps[0].Success);
            Assert.Contains("steht jetzt auf 10", steps[0].Message);
            (steps, _) = await Act(new ComputerWebAction("type", ElementIndex: range, Text: "viel"));
            Assert.False(steps[0].Success);
            (steps, _) = await Act(new ComputerWebAction("type", ElementIndex: date, Text: "2026-12-22"));
            Assert.Equal("Eingestellt: 2026-12-22", steps[0].Message);
            (steps, _) = await Act(new ComputerWebAction("type", ElementIndex: date, Text: "22.12.2026"));
            Assert.False(steps[0].Success);
            (steps, _) = await Act(new ComputerWebAction("type", ElementIndex: locked, Text: "neu"));
            Assert.False(steps[0].Success);

            // The window of the browser itself.
            (steps, _) = await Act(new ComputerWebAction("window", WindowAction: "maximize"));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Contains("(maximiert)", steps[0].Message);
            (steps, _) = await Act(new ComputerWebAction("window", WindowAction: "resize", Width: 1100, Height: 760));
            Assert.Contains("1100 × 760", steps[0].Message);

            // The source of a formula is no hidden part of the page.
            var (search, _) = await browser.QueryAsync(session, run, "\\frac{a}{2}", 3000, token);
            Assert.Equal("exact", search["found"]!.GetValue<string>());

            await Act(new ComputerWebAction("scroll", Text: "Abschnitt 20"));
            state = await browser.ObserveAsync(session, run, 3000, token);
            Assert.Contains("Abschnitt 20", Headings());
            Assert.Equal(("Flächen", 12), (Headings()[0], Headings().Length));
            Assert.Equal("Abschnitt 20", state.Content["scroll"]!["section"]!.GetValue<string>());
        }
        finally
        {
            server.Stop();
            await browser.DisposeAsync();
            await CloseTestBrowserAsync(root);
        }
    }

    [Fact]
    public async Task TheBrowserClosesProperlyWithItsLastRunAndStartsAgainForTheNext()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_LIVE_BROWSER_TEST") != "1"
            || Environment.GetEnvironmentVariable("MISSUM_COMPUTER_BROWSER_ROOT") is not { Length: > 0 } root) return;
        var (server, prefix) = Serve(static _ => Task.FromResult(Page));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var browser = new ComputerBrowser(root);
        using var desktop = new ComputerDesktopBroker(new ComputerActionApprovalService(), null!, null, browser);
        try
        {
            Guid first = Guid.NewGuid(), second = Guid.NewGuid();
            async Task<ComputerWebState> Open(Guid session, string run)
            {
                desktop.Begin(session, run);
                desktop.SetSurface(session, run, "web");
                var (steps, state) = await browser.ActAsync(session, run, [new("navigate", Url: prefix)], token);
                Assert.True(steps[0].Success, steps[0].Message);
                return state;
            }
            await Open(first, "a");
            await Open(second, "b");
            var id = Assert.IsType<int>(await browser.ProcessIdAsync(token));
            using var process = System.Diagnostics.Process.GetProcessById(id);

            // Another chat still works: only the tab of the finished one goes.
            desktop.End(first, "a");
            await desktop.BrowserClosed.WaitAsync(token);
            Assert.False(process.HasExited);
            Assert.False(browser.HasTab(first));
            Assert.True(browser.HasTab(second));

            // The next run is there already when the last one ends: the browser stays for it.
            desktop.End(second, "b");
            await Open(first, "c");
            await desktop.BrowserClosed.WaitAsync(token);
            Assert.False(process.HasExited);

            // Nobody works in it any more: it ends itself, and a later run gets a new one.
            desktop.End(first, "c");
            await desktop.BrowserClosed.WaitAsync(token);
            Assert.True(process.HasExited);
            Assert.Contains("Preisliste", (await Open(first, "d")).Content.ToJsonString());
            Assert.NotEqual(id, await browser.ProcessIdAsync(token));

            desktop.End(first, "d");
            await desktop.BrowserClosed.WaitAsync(token);
            Assert.Null(await browser.ProcessIdAsync(token));
            // Chrome notes a proper end in its profile; after a crash it would offer to restore the pages.
            using var preferences = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(browser.ProfileDirectory, "Default", "Preferences"), token));
            Assert.Equal("Normal", preferences.RootElement.GetProperty("profile").GetProperty("exit_type").GetString());
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task ObserveAndActDriveTheMissumBrowser()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_LIVE_BROWSER_TEST") != "1"
            || Environment.GetEnvironmentVariable("MISSUM_COMPUTER_BROWSER_ROOT") is not { Length: > 0 } root) return;
        using var server = new HttpListener();
        var port = Random.Shared.Next(41000, 49000);
        var prefix = $"http://127.0.0.1:{port}/";
        server.Prefixes.Add(prefix);
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                var html = context.Request.Url!.AbsolutePath switch
                {
                    "/ergebnis" => $"<html><head><title>Ergebnis</title></head><body><h1>Treffer für {WebUtility.HtmlEncode(context.Request.QueryString["q"])}</h1></body></html>",
                    "/zweite" => "<html><head><title>Zweite Seite</title></head><body><h1>Angekommen</h1></body></html>",
                    "/neu" => "<html><head><title>Neuer Tab</title></head><body><h1>Im neuen Tab</h1></body></html>",
                    "/sanft" => SmoothPage,
                    _ => Page,
                };
                var bytes = Encoding.UTF8.GetBytes(html);
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var session = Guid.NewGuid();
        const string run = "run-live";
        var browser = new ComputerBrowser(root);
        try
        {
            async Task<(IReadOnlyList<ComputerWebStepResult> Steps, ComputerWebState State)> Act(params ComputerWebAction[] actions) =>
                await browser.ActAsync(session, run, actions, token);

            var (steps, state) = await Act(new ComputerWebAction("navigate", Url: prefix));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.True(state.Complete);
            Assert.Equal("Missum Testseite", state.Content["title"]!.GetValue<string>());
            Assert.Contains("Basis kostet 10 Euro", state.Content["text"]!.GetValue<string>());
            Assert.True(state.Content["moreBelow"]!.GetValue<bool>());
            Assert.False(state.Content.ContainsKey("doc"));
            var elements = state.Content["elements"]!.AsArray();
            int Index(Func<JsonNode, bool> match) => elements.First(item => item is not null && match(item))!["i"]!.GetValue<int>();
            var button = Index(item => item["text"]?.GetValue<string>() == "Markieren");
            var field = Index(item => item["placeholder"]?.GetValue<string>() == "Suchbegriff");
            var select = Index(item => item["tag"]?.GetValue<string>() == "select");
            var link = Index(item => item["text"]?.GetValue<string>() == "Zur zweiten Seite");
            var popup = Index(item => item["text"]?.GetValue<string>() == "Neuer Tab");

            // A click on the same page reports only what changed, and the numbers stay with their elements.
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: button));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.False(state.Complete);
            Assert.Contains("Geklickt", state.Content["text"]!.GetValue<string>());
            Assert.Contains("Noch nicht geklickt", state.Content["textRemoved"]!.GetValue<string>());
            (steps, _) = await Act(new ComputerWebAction("select", ElementIndex: select, Text: "blau"));
            Assert.True(steps[0].Success, steps[0].Message);

            // The whole page is searchable without scrolling.
            var (found, _) = await browser.QueryAsync(session, run, "Premium", 3000, token);
            Assert.Equal("exact", found["found"]!.GetValue<string>());
            Assert.Contains("Premium kostet 99 Euro", found["lines"]!.GetValue<string>());

            (steps, state) = await Act(new ComputerWebAction("scroll"));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.True(state.Complete);
            Assert.True(state.Content["scroll"]!["y"]!.GetValue<int>() > 0);

            // A newly loaded page numbers its elements anew: numbers of the old document are reported, not guessed.
            (steps, state) = await Act(new ComputerWebAction("navigate", Url: prefix), new ComputerWebAction("type", ElementIndex: field, Text: "x"));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.False(steps[1].Success);
            Assert.True(state.Complete);
            elements = state.Content["elements"]!.AsArray();
            field = Index(item => item["placeholder"]?.GetValue<string>() == "Suchbegriff");
            link = Index(item => item["text"]?.GetValue<string>() == "Zur zweiten Seite");
            popup = Index(item => item["text"]?.GetValue<string>() == "Neuer Tab");
            // Several steps in one call on the same page: type and submit.
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: field), new ComputerWebAction("type", ElementIndex: field, Text: "Relativität", Submit: true));
            Assert.All(steps, step => Assert.True(step.Success, step.Message));
            Assert.Equal("Ergebnis", state.Content["title"]!.GetValue<string>());
            Assert.Contains("Treffer für Relativität", state.Content["text"]!.GetValue<string>());

            (_, state) = await Act(new ComputerWebAction("back"));
            Assert.Equal("Missum Testseite", state.Content["title"]!.GetValue<string>());
            elements = state.Content["elements"]!.AsArray();
            link = Index(item => item["text"]?.GetValue<string>() == "Zur zweiten Seite");
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: link));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Equal("Zweite Seite", state.Content["title"]!.GetValue<string>());

            // Links for a new tab open in the same tab; a window the page opens itself is followed.
            (_, state) = await Act(new ComputerWebAction("back"));
            elements = state.Content["elements"]!.AsArray();
            popup = Index(item => item["text"]?.GetValue<string>() == "Neuer Tab");
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: popup));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Null(state.Notice);
            Assert.Equal("Neuer Tab", state.Content["title"]!.GetValue<string>());
            (_, state) = await Act(new ComputerWebAction("back"));
            elements = state.Content["elements"]!.AsArray();
            var window = Index(item => item["text"]?.GetValue<string>() == "Fenster öffnen");
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: window));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.True(state.Notice is not null, state.Content["title"] + " · " + steps[0].Message);
            Assert.Equal("Neuer Tab", state.Content["title"]!.GetValue<string>());

            // A stale number is reported, not guessed; the batch stops at it.
            (steps, _) = await Act(new ComputerWebAction("click", ElementIndex: 9999), new ComputerWebAction("back"));
            Assert.Single(steps);
            Assert.False(steps[0].Success);

            // Jump to a text found far below and work with cells the page draws anew on every click.
            (steps, state) = await Act(new ComputerWebAction("navigate", Url: prefix));
            (steps, state) = await Act(new ComputerWebAction("scroll", Text: "Gitter"));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.True(state.Content["scroll"]!["y"]!.GetValue<int>() > 2000);
            elements = state.Content["elements"]!.AsArray();
            Assert.True(elements.Any(item => item?["text"]?.GetValue<string>() == "cell=0,0"), state.Content.ToJsonString());
            var cells = Enumerable.Range(0, 4).Select(c => Index(item => item["text"]?.GetValue<string>() == "cell=0," + c)).ToArray();
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: cells[0]), new ComputerWebAction("click", ElementIndex: cells[2]));
            Assert.All(steps, step => Assert.True(step.Success, step.Message));
            // The numbers stayed with the cells: the result names two changed cells, nothing new or removed.
            Assert.False(state.Complete);
            var changed = state.Content["changed"]!.AsArray();
            Assert.Equal([cells[0], cells[2]], changed.Select(item => item!["i"]!.GetValue<int>()).Order());
            Assert.All(changed, item => Assert.Equal("#fec700", item!["fill"]!.GetValue<string>()));
            Assert.False(state.Content.ContainsKey("added"));
            (steps, _) = await Act(new ComputerWebAction("scroll", Text: "gibt es nicht"));
            Assert.False(steps[0].Success);

            // A page still scrolling after a jump: the state shows where it ends up, and the click hits the button.
            (steps, _) = await Act(new ComputerWebAction("navigate", Url: prefix + "sanft"));
            Assert.True(steps[0].Success, steps[0].Message);
            (steps, state) = await Act(new ComputerWebAction("navigate", Url: prefix + "sanft#kapitel"));
            Assert.True(steps[0].Success, steps[0].Message);
            elements = state.Content["elements"]!.AsArray();
            var counter = Index(item => item["text"]?.GetValue<string>() == "Zählen");
            (steps, state) = await Act(new ComputerWebAction("click", ElementIndex: counter));
            Assert.True(steps[0].Success, steps[0].Message);
            Assert.Contains("Gezählt 1", state.Content.ToJsonString(new JsonSerializerOptions
                { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

            var picture = await browser.CaptureAsync(session, token);
            Assert.Equal([137, 80, 78, 71], picture[..4]);
            Assert.NotNull(await browser.ProcessIdAsync(token));
        }
        finally
        {
            server.Stop();
            await browser.DisposeAsync();
            await CloseTestBrowserAsync(root);
        }
    }

    /// <summary>Closes only the browser of the temporary test profile, over its own DevTools port.</summary>
    private static async Task CloseTestBrowserAsync(string root)
    {
        var portFile = Path.Combine(root, "Browser", "DevToolsActivePort");
        if (!File.Exists(portFile)) return;
        using var reader = new StreamReader(new FileStream(portFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var port = await reader.ReadLineAsync();
        using var http = new HttpClient();
        string text;
        try { text = await http.GetStringAsync($"http://127.0.0.1:{port}/json/version"); }
        catch (HttpRequestException) { return; } // Already closed (the port file of an earlier browser).
        using var version = JsonDocument.Parse(text);
        await using var browser = await ComputerCdpConnection.ConnectAsync(
            new Uri(version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!), CancellationToken.None);
        try { await browser.SendAsync("Browser.close", null, TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or System.Net.WebSockets.WebSocketException) { }
    }
}
