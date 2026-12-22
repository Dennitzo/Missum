using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Models;
using Missum.Core.Coding;

namespace Missum.Tests;

public sealed class SciencePublicationToolLiveTests
{
    private static readonly string[] CheckArguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", "Publikation-erzeugen.ps1", "-CheckOnly"];
    private static readonly string[] BuildArguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", "Publikation-erzeugen.ps1"];

    [Fact]
    [Trait("Category", "Live")]
    public async Task CodingCommandReceivesPublicationTitleFailureAndKeepsPreviousPdf()
    {
        var package = Environment.GetEnvironmentVariable("MISSUM_PUBLICATION_TOOL_PACKAGE");
        if (string.IsNullOrWhiteSpace(package)) return;
        var project = Path.Combine(Path.GetTempPath(), "missum-publication-feedback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(project);
        try
        {
            await SciencePublicationScaffold.EnsureFromPackageAsync(ChatMode.ClaudeScience, project, package);
            var source = Path.Combine(project, "Publikation.md");
            await File.WriteAllTextAsync(source, "# Kurzer Titel\n\n## Einleitung\n\nEine Testpublikation.\n", new UTF8Encoding(false));
            var executor = new LocalCodingToolExecutor(project);
            var args = JsonSerializer.SerializeToElement(new
            {
                executable = "powershell.exe", workingDirectory = ".", timeoutSeconds = 120,
                arguments = BuildArguments,
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var successful = await executor.ExecuteAsync("coding.command", args, timeout.Token);
            Assert.True(successful.GetProperty("success").GetBoolean(), successful.GetRawText());
            var pdf = Path.Combine(project, "Publikation.pdf");
            var previous = await File.ReadAllBytesAsync(pdf, timeout.Token);
            Assert.True(previous.Length > 1024);

            const string title = "Quecksilber: Systematische Interdisziplinäre Untersuchung eines besonderen Elements";
            await File.WriteAllTextAsync(source, $"# {title}\n\n## Einleitung\n\nEine Testpublikation.\n", new UTF8Encoding(false), timeout.Token);
            var failed = await executor.ExecuteAsync("coding.command", args, timeout.Token);
            Assert.False(failed.GetProperty("success").GetBoolean(), failed.GetRawText());
            Assert.Equal(2, failed.GetProperty("exitCode").GetInt32());
            var output = failed.GetProperty("stdout").GetString() ?? "";
            Assert.Contains("Publikationstitel", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Quecksilber", output, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(previous, await File.ReadAllBytesAsync(pdf, timeout.Token));
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(project, "publication-build.json"), timeout.Token));
            Assert.Equal("error", report.RootElement.GetProperty("status").GetString());
            Assert.NotEmpty(report.RootElement.GetProperty("errors").EnumerateArray());
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task LeftoverMarkupCaptionsAndReferencesAreTypesetOrReportedWithTheirLine()
    {
        var package = Environment.GetEnvironmentVariable("MISSUM_PUBLICATION_TOOL_PACKAGE");
        if (string.IsNullOrWhiteSpace(package)) return;
        var project = Path.Combine(Path.GetTempPath(), "missum-publication-markup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(project, "work"));
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(project, "work", "bild.png"), Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            var source = Path.Combine(project, "Publikation.md");
            var text = "# Probe\n\nKurz.\n\n## 1. Erstes Kapitel\n\n### 1.1 Ein Anfang\n\n*" + string.Concat(Enumerable.Repeat("Dieser Satz füllt nur. ", 30)).Trim()
                + "*\n\n![Menge $\\{a,b\\}$ mit $\\sigma_{\\max}$ und n_W](work/bild.png)\n\n![Bereich $[a,b]$ mit Klammern](work/bild.png)\n\n"
                + "## Kapitel ohne Nummer\n\nText.\n\n## 2. Zweites Kapitel\n\n### 2.1 Ein Abschnitt\n\n"
                + "Eigene Verweise: Kapitel 2, Abschnitt 2.1, §2.1, §§1.1–2.1. Quelle: [Autor2001, Abschn. 2.1].\n\n"
                + "## Literatur\n\n[1] Autor: Werk, Kapitel 2, 2001.\n";
            await File.WriteAllTextAsync(source, text, new UTF8Encoding(false));
            var build = await RunRendererAsync(package, project, checkOnly: false);
            Assert.Equal("success", build.GetProperty("status").GetString());
            Assert.Equal([(19, "numbering"), (21, "numbering")], Warnings(build));
            using (var pdf = UglyToad.PdfPig.PdfDocument.Open(Path.Combine(project, "Publikation.pdf")))
            {
                var words = string.Join(' ', pdf.GetPages().SelectMany(static page => page.GetWords()).Select(static word => word.Text));
                Assert.Contains("Kapitel 3, Abschnitt 3.1, §3.1, §§1.1–3.1. Quelle: [Autor2001, Abschn. 2.1].", words, StringComparison.Ordinal);
                Assert.Contains("Werk, Kapitel 2, 2001.", words, StringComparison.Ordinal);
                Assert.Contains("Abbildung 1.2", words, StringComparison.Ordinal);
                Assert.DoesNotContain("*", words, StringComparison.Ordinal);
                Assert.DoesNotContain("\\", words, StringComparison.Ordinal);
                Assert.Equal(2, pdf.GetPages().Sum(static page => page.GetImages().Count()));
            }
            // An unchanged second build reuses the PDF and still shows the warnings.
            var again = await RunRendererAsync(package, project, checkOnly: false);
            Assert.Equal("up-to-date", again.GetProperty("status").GetString());
            Assert.Equal(2, Warnings(again).Length);

            // The same leftover in code and twice in the text: only the text counts, each with its own line.
            await File.WriteAllTextAsync(source, "# Probe\n\n## Modell $x$\n\n```text\nRest * hier\n```\n\nRest * hier\n\nRest * hier und $y$ mit \\cdot\n", new UTF8Encoding(false));
            Assert.Equal([(9, "emphasis"), (11, "emphasis"), (11, "latex")], Warnings(await RunRendererAsync(package, project, checkOnly: true)));

            // An intended character, an index star and code in a link text are no leftovers.
            await File.WriteAllTextAsync(source, "# Probe\n\n## Modell $x$\n\nIndex b_*, \\*frei\\*, G\\_erweitert und [`a_b`](work/a.md); *kursiv **fett***.\n", new UTF8Encoding(false));
            Assert.Empty(Warnings(await RunRendererAsync(package, project, checkOnly: true)));

            await File.WriteAllTextAsync(source, "# Probe\n\n## Modell\n\n![Mit $z$](work/mein bild.png)\n", new UTF8Encoding(false));
            var failed = await RunRendererAsync(package, project, checkOnly: true);
            Assert.Equal(2, failed.GetProperty("exitCode").GetInt32());
            var error = Assert.Single(failed.GetProperty("errors").EnumerateArray());
            Assert.Equal("figure", error.GetProperty("kind").GetString());
            Assert.Equal("![Mit $z$](work/mein bild.png)", error.GetProperty("source").GetString());
            Assert.Equal(5, error.GetProperty("sourceLocations")[0].GetProperty("line").GetInt32());
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task HeadingsStayWithTheirTextAndPunctuationWithItsFormula()
    {
        var package = Environment.GetEnvironmentVariable("MISSUM_PUBLICATION_TOOL_PACKAGE");
        if (string.IsNullOrWhiteSpace(package)) return;
        var project = Path.Combine(Path.GetTempPath(), "missum-publication-breaks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(project);
        try
        {
            var text = new StringBuilder("# Umbruch\n\n");
            for (var section = 1; section <= 90; section++)
            {
                text.Append("## Thema").Append(section).Append("\n\n");
                // Lines of different lengths, so formulas reach every position of a line and headings of a page.
                for (var item = 0; item < 14 + section % 5; item++)
                    text.Append("Wort").Append('x', (section * 7 + item * 3) % 17).Append(" $\\psi_{").Append(item).Append("}(x)$, ($v^2$). ");
                text.Append("\n\n");
            }
            text.Append("Die lange Formel $").AppendJoin(" + ", Enumerable.Range(1, 60).Select(static index => "x_{" + index + "}")).Append("$, Ende.\n");
            await File.WriteAllTextAsync(Path.Combine(project, "Publikation.md"), text.ToString(), new UTF8Encoding(false));
            Assert.Equal("success", (await RunRendererAsync(package, project, checkOnly: false)).GetProperty("status").GetString());
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(Path.Combine(project, "Publikation.pdf"));
            int body = 0, punctuationFirst = 0, headingsLast = 0;
            foreach (var page in pdf.GetPages())
            {
                // Without the running header, the page number and the vertical label in the margin.
                var letters = page.Letters.Where(letter => letter.Value.Trim().Length > 0
                    && letter.StartBaseLine.Y > 50 && letter.StartBaseLine.Y < page.Height - 60 && letter.StartBaseLine.X > 60).ToList();
                if (letters.Count == 0 || page.Text.Contains("Inhaltsverzeichnis", StringComparison.Ordinal)) continue;
                var left = letters.Min(static letter => letter.StartBaseLine.X);
                punctuationFirst += letters.Count(letter => letter.StartBaseLine.X < left + 1 && (letter.Value is "," or "." or ")"));
                Assert.All(letters, letter => Assert.True(letter.EndBaseLine.X < page.Width - 20, "Die Formel ragt über den Rand."));
                // Headings are larger than body text; the last line of a page never is one.
                var bottom = letters.Min(static letter => letter.StartBaseLine.Y);
                if (letters.Any(letter => letter.StartBaseLine.Y < bottom + 3 && letter.PointSize > 12)) headingsLast++;
                body++;
            }
            Assert.True(body >= 5);
            Assert.Equal((0, 0), (punctuationFirst, headingsLast));
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    private static (int, string?)[] Warnings(JsonElement report) => [.. report.GetProperty("warnings").EnumerateArray()
        .Select(static item => (item.GetProperty("sourceLocations")[0].GetProperty("line").GetInt32(), item.GetProperty("kind").GetString()))];

    private static async Task<JsonElement> RunRendererAsync(string package, string project, bool checkOnly)
    {
        var start = new ProcessStartInfo(Path.Combine(package, "Renderer", "Missum.Publication.Cli.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add(project);
        if (checkOnly) start.ArgumentList.Add("--check-only");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var process = Process.Start(start)!;
        _ = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(project, "publication-build.json"), timeout.Token));
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task ShippedToolInstallsAndRendersFromAnotherWorkingDirectoryWithoutSdk()
    {
        var package = Environment.GetEnvironmentVariable("MISSUM_PUBLICATION_TOOL_PACKAGE");
        if (string.IsNullOrWhiteSpace(package)) return;
        var project = Path.Combine(Path.GetTempPath(), "missum-publication-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(project);
        try
        {
            await SciencePublicationScaffold.EnsureFromPackageAsync(ChatMode.ClaudeScience, project, package);
            var script = Path.Combine(project, "Publikation-erzeugen.ps1");
            Assert.True(File.Exists(script));
            Assert.True(File.Exists(Path.Combine(project, ".publication-renderer", "Missum.Publication.Cli.exe")));
            const string markdown = "# Publikationsprüfung\n\n## Modell\n\nDie Gleichung $E=mc^2$ und $$\\int_0^1 x^2\\,dx=\\frac13.$$\n\n## Literatur und Daten\n\nTest des mitgelieferten Werkzeugs.\n";
            var source = Path.Combine(project, "Publikation.md");
            await File.WriteAllTextAsync(source, markdown, new UTF8Encoding(false));
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetTempPath(),
            };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
            Assert.True(process.ExitCode == 0, await stdout + await stderr);
            Assert.Equal(markdown, await File.ReadAllTextAsync(source));
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(project, "publication-build.json")));
            Assert.Equal("success", report.RootElement.GetProperty("status").GetString());
            Assert.Equal(2, report.RootElement.GetProperty("counts").GetProperty("mathRendered").GetInt32());
            Assert.Empty(report.RootElement.GetProperty("errors").EnumerateArray());
            Assert.True(new FileInfo(Path.Combine(project, "Publikation.pdf")).Length > 1024);
            var executor = new LocalCodingToolExecutor(project);
            var checkedByTool = await executor.ExecuteAsync("coding.command", JsonSerializer.SerializeToElement(new
            {
                executable = "powershell.exe", workingDirectory = ".", timeoutSeconds = 120,
                arguments = CheckArguments,
            }), timeout.Token);
            Assert.True(checkedByTool.GetProperty("success").GetBoolean(), checkedByTool.GetRawText());
            Assert.Equal(markdown, await File.ReadAllTextAsync(source));
        }
        finally { Directory.Delete(project, recursive: true); }
    }
}
