using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_LEANNET=growing: opens the "Lean" tab on an empty new project inside the smoke data
/// directory and lets the project grow proof by proof, the way an agent writes it. Each step only writes
/// files; the tab must pick them up by itself (watcher or timer). Checks the empty state, the node count
/// per step, one ring per chapter, all six statuses and that the status colors match the legend and stay
/// apart. Writes leannet-grow-*.png and native-leannet-growing-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task VerifyGrowingLeanNetSmokeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Lean-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        var project = Path.Combine(App.Current.DataDirectory, "NeuesProjekt");
        Directory.CreateDirectory(project);
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var checks = new Dictionary<string, object?>();
        var steps = new List<object>();
        var report = new Dictionary<string, object?> { ["project"] = project, ["steps"] = steps };
        await NavigateAsync("mode.switch", new { chatMode = "claudescience" });
        await Task.Delay(800);

        void Write(string relative, string text) =>
            File.WriteAllText(Path.Combine(project, relative.Replace('/', Path.DirectorySeparatorChar)), text, new UTF8Encoding(false));
        void WriteProof(string relative, string text)
        {
            var path = Path.Combine(project, "work", "lean", relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        var receiptNumber = 0;
        void WriteReceipt(string relative, string text, bool accepted, string? hash = null)
        {
            var sha = hash ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            var name = Path.GetFileNameWithoutExtension(relative);
            var receipts = Path.Combine(project, "work", "lean", ".missum", "receipts");
            Directory.CreateDirectory(receipts);
            File.WriteAllText(Path.Combine(receipts, $"receipt-{++receiptNumber}.json"), JsonSerializer.Serialize(new
            {
                operation = "check", success = accepted, formalVerification = accepted ? "KernelAccepted" : "Rejected",
                axiomAudit = accepted ? "passed" : "skipped", message = accepted ? "" : "type mismatch",
                source = "lean/" + relative, sourceSha256 = sha, sourceFileSha256 = sha,
                proofs = new[] { new { declaration = char.ToLowerInvariant(name[0]) + name[1..], statement = "True", axioms = Array.Empty<string>() } },
            }), new UTF8Encoding(false));
        }
        static string Header(string title, int chapter, string dependsOn) =>
            $"/-\nBeweis: {title}\nKapitel: {chapter}\nBaut auf: {dependsOn}\nAussage: {title} gilt.\n-/\n\n";

        var previousOwner = _session;
        var previousMode = _mode;
        try
        {
            _session = Guid.NewGuid(); _mode = "claudescience";
            _leanSmokeWorkspace = project;
            RenderSessionTabs();
            OpenLeanView();
            await WaitForPublicationSmokeAsync(() => _leanView is { IsReady: true, DeliveredNet: not null }, "Das Lean-Beweisnetz wurde nicht angezeigt.");
            await Task.Delay(600);
            checks["emptyState"] = await _leanView!.EvaluateForSmokeAsync(
                "(function(){var e=document.getElementById('empty');return getComputedStyle(e).display!=='none'&&document.querySelectorAll('.node').length===0;})()") == "true";
            report["empty"] = await CaptureWindowAsync("leannet-grow-0-empty.png");

            var kern = "theorem kern : True := trivial\n";
            var strom = Header("Strom", 3, "Basis/Kern") + "theorem strom : True := trivial\n";
            var lorentz = Header("Lorentz", 5, "Relativistisch/Strom") + "theorem lorentz : True := trivial\n";
            var bruch = Header("Bruch", 5, "Basis/Kern") + "theorem bruch : 1 = 1 := rfl\n";
            var growth = new (string Name, Action Write, int Nodes, string[] Rings)[]
            {
                ("1-centre", () => WriteProof("Basis/Kern.lean", kern), 1, []),
                ("2-branch", () => { WriteReceipt("Basis/Kern.lean", kern, accepted: true); WriteProof("Relativistisch/Strom.lean", strom); }, 2, ["Kap. 3"]),
                ("3-open", () => WriteProof("Feld/Energie.lean", "theorem energie : 1 = 2 := by\n  sorry\n"), 3, ["Kap. 3", "ohne Kapitel"]),
                ("4-gap", () => WriteProof("Feld/Kopplung.lean", Header("Kopplung", 4, "Feld/Energie; Feld/Eichung") + "theorem kopplung : True := trivial\n"),
                    5, ["Kap. 3", "Kap. 4", "ohne Kapitel"]),
                ("5-statuses", () =>
                {
                    WriteProof("Relativistisch/Lorentz.lean", lorentz); WriteReceipt("Relativistisch/Lorentz.lean", lorentz, accepted: true);
                    WriteProof("Feld/Bruch.lean", bruch); WriteReceipt("Feld/Bruch.lean", bruch, accepted: false);
                    WriteReceipt("Relativistisch/Strom.lean", strom, accepted: true, hash: new string('a', 64));
                }, 7, ["Kap. 3", "Kap. 4", "Kap. 5", "ohne Kapitel"]),
                ("6-publication", () =>
                {
                    WriteProof("Feld/Eichung.lean", Header("Eichung", 4, "Basis/Kern") + "theorem eichung : True := trivial\n");
                    Write("Publikation.md", "# Neues Projekt\n\n## 6. Energie\n\nBeleg: `work/lean/Feld/Energie.lean`.\n");
                }, 7, ["Kap. 3", "Kap. 4", "Kap. 5", "Kap. 6"]),
            };
            foreach (var (name, write, expectedNodes, expectedRings) in growth)
            {
                var clock = Stopwatch.StartNew();
                write();
                JsonElement net = default;
                var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
                while (true)
                {
                    if (_leanView.DeliveredNet is { } json)
                    {
                        net = JsonDocument.Parse(json).RootElement;
                        if (net.GetProperty("nodes").GetArrayLength() == expectedNodes
                            && net.GetProperty("rings").EnumerateArray().Select(ring => ring.GetProperty("label").GetString()).SequenceEqual(expectedRings)) break;
                    }
                    if (DateTimeOffset.UtcNow >= deadline) break;
                    await Task.Delay(100);
                }
                var seconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
                var nodes = net.GetProperty("nodes").EnumerateArray().ToArray();
                var rings = net.GetProperty("rings").EnumerateArray().Select(ring => ring.GetProperty("label").GetString()).ToArray();
                // Let the page draw the update (and the pulse of the new proofs) before counting and capturing.
                await Task.Delay(900);
                var drawn = await _leanView.EvaluateForSmokeAsync("document.querySelectorAll('.node').length");
                checks["step" + name] = nodes.Length == expectedNodes && rings.SequenceEqual(expectedRings) && drawn == expectedNodes.ToString(System.Globalization.CultureInfo.InvariantCulture);
                steps.Add(new
                {
                    step = name, seconds, nodes = nodes.Length, drawn, rings,
                    root = nodes.Where(node => node.GetProperty("root").GetBoolean()).Select(node => node.GetProperty("id").GetString()).FirstOrDefault(),
                    status = nodes.GroupBy(node => node.GetProperty("status").GetString()).ToDictionary(group => group.Key ?? "", group => group.Count()),
                    picture = await CaptureWindowAsync($"leannet-grow-{name}.png"),
                });
                if (name == "5-statuses")
                {
                    // Every status drawn in the web must look like its legend entry and differ from the others.
                    var colors = await _leanView.EvaluateForSmokeAsync("""
                        (function(){
                          var fill={};document.querySelectorAll('.node').forEach(function(g){var s=g.getAttribute('data-status');var c=g.querySelector('.inner circle');
                            if(s&&c&&!g.classList.contains('root')&&!fill[s]){var st=getComputedStyle(c);fill[s]=s==='missing'||s==='stale'?st.stroke:st.fill;}});
                          return JSON.stringify({fill:fill});})()
                        """);
                    var parsed = JsonDocument.Parse(JsonSerializer.Deserialize<string>(colors ?? "\"{}\"") ?? "{}").RootElement.Clone();
                    report["colors"] = parsed;
                    string Fill(string status) => parsed.GetProperty("fill").TryGetProperty(status, out var value) ? value.GetString() ?? "" : "";
                    // The legend is in the sidebar; its marks use the colors of the web.
                    static string Rgb(Microsoft.UI.Xaml.Media.SolidColorBrush brush) => $"rgb({brush.Color.R}, {brush.Color.G}, {brush.Color.B})";
                    string LegendColor(Missum.Core.Research.LeanNetStatus status) => Rgb(LeanStatusBrush(status, root: false));
                    report["legend"] = Enum.GetValues<Missum.Core.Research.LeanNetStatus>().ToDictionary(status => status.ToString(), LegendColor);
                    var main = new[] { Fill("verified"), Fill("unchecked"), Fill("open"), Fill("failed") };
                    checks["statusColorsDistinct"] = main.All(value => value.Length > 0) && main.Distinct().Count() == main.Length;
                    checks["legendMatchesWeb"] = Fill("verified") == LegendColor(Missum.Core.Research.LeanNetStatus.Verified) && Fill("stale") == LegendColor(Missum.Core.Research.LeanNetStatus.Stale)
                        && Fill("unchecked") == LegendColor(Missum.Core.Research.LeanNetStatus.Unchecked) && Fill("open") == LegendColor(Missum.Core.Research.LeanNetStatus.Open)
                        && Fill("failed") == LegendColor(Missum.Core.Research.LeanNetStatus.Failed) && Fill("missing") == LegendColor(Missum.Core.Research.LeanNetStatus.Missing);
                }
            }
        }
        finally
        {
            HideLeanView();
            _leanSmokeWorkspace = null;
            _session = previousOwner; _mode = previousMode;
            ShowChatView(); RenderSessionTabs();
        }
        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-leannet-growing-validation.json"),
            JsonSerializer.Serialize(report, Missum.App.Services.Meetings.MeetingJson.Indented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Lean-Wachstums-Smoke fehlgeschlagen: " + string.Join(", ", failed));
    }
}
