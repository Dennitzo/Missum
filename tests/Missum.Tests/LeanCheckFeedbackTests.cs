using System.Diagnostics;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Coding;

namespace Missum.Tests;

/// <summary>What a failed Lean check tells its author: the place of a rejection and every compiler error with its source line and goal.</summary>
public sealed class LeanCheckFeedbackTests
{
    private static readonly string[] FineTheorems = ["t1", "t4"];
    private static readonly string[] RawDiagnostics = ["/sandbox/work/lean/.missum/audit/MissumAudit1.lean:13:6: error: unsolved goals"];
    private static readonly string[] Pythons = ["python", "python3"];
    [Fact]
    public void RejectedCharacterNamesLineColumnAndText()
    {
        var error = Assert.Throws<InvalidDataException>(() => LeanProofSourceContract.Validate(
            "import Mathlib\n\n-- siehe Punkt #3 der Liste\ntheorem t : True := trivial\n"));
        Assert.Contains("Zeile 3, Spalte 16", error.Message);
        Assert.Contains("siehe Punkt #3 der Liste", error.Message);
    }

    [Fact]
    public void RejectedWordNamesItsLine()
    {
        var error = Assert.Throws<InvalidDataException>(() => LeanProofSourceContract.Validate(
            "import Mathlib\r\ntheorem t : 1 = 1 := rfl\r\n-- gilt im System der Gleichungen\r\n"));
        Assert.Contains("'System'", error.Message);
        Assert.Contains("Zeile 3, Spalte 12", error.Message);
    }

    [Fact]
    public void FailureMessageShowsTheFirstErrorsWithSourceLineAndGoal()
    {
        var lean = JsonSerializer.SerializeToElement(new
        {
            errorCount = 3,
            theoremsWithoutErrors = FineTheorems,
            errors = new object[]
            {
                new { line = 11, column = 7, source = "rw [div_self hx]", theorem = "t5", message = "Tactic `rewrite` failed\n⊢ (fun u => u / x) x = 1" },
                new { line = 15, column = 3, source = "ring", theorem = "t6", message = "No goals to be solved" },
                new { line = 20, column = 3, source = "simp", theorem = "t7", message = "simp made no progress" },
            },
        });
        var message = LocalToolBroker.LeanErrorSummary(lean)!;
        Assert.StartsWith("Lean-Prüfung fehlgeschlagen: 3 Fehler", message);
        Assert.Contains("Zeile 11 (t5): rw [div_self hx]", message);
        Assert.Contains("⊢ (fun u => u / x) x = 1", message);
        Assert.Contains("Zeile 15 (t6): ring", message);
        Assert.DoesNotContain("t7", message);
        Assert.Contains("Ohne Fehler: t1, t4.", message);
        Assert.Null(LocalToolBroker.LeanErrorSummary(JsonSerializer.SerializeToElement(new { message = "x" })));
    }

    [Fact]
    public void ChatShowsTheErrorReportInsteadOfRawCompilerLines()
    {
        var output = JsonSerializer.SerializeToElement(new
        {
            success = false,
            lean = new
            {
                errorCount = 4,
                diagnostics = RawDiagnostics,
                errors = new[] { new { line = 11, source = "rw [div_self hx]", theorem = "t5", message = "Tactic `rewrite` failed" } },
            },
        });
        var blocks = NativeToolResultFormatter.Receipt(ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { source = "theorem t5 : True := trivial" }), output, "failed").ToArray();
        var report = Assert.Single(blocks, static block => block.Title == "Lean-Fehler").Text;
        Assert.Contains("Zeile 11 · t5\n  rw [div_self hx]\nTactic `rewrite` failed", report);
        Assert.Contains("insgesamt 4 Fehler", report);
        Assert.DoesNotContain(blocks, static block => block.Text.Contains("MissumAudit1", StringComparison.Ordinal));
    }

    /// <summary>A search or a counter check is no failed proof, and a compiled draft is no accepted one.</summary>
    [Fact]
    public void TheAppNamesSearchCounterChecksAndDraftsAsWhatTheyAre()
    {
        static NativeToolResultFormatter.Block[] Show(string input, string output) => [.. NativeToolResultFormatter.Receipt(ClientToolNames.MathFormalProof,
            JsonSerializer.Deserialize<JsonElement>(input), JsonSerializer.Deserialize<JsonElement>(output), "completed")];
        var search = Show("""{"operation":"search","query":["div_le_iff"]}""",
            """{"success":true,"operation":"search","treffer":[{"frage":"div_le_iff","namen":[{"name":"div_le_iff₀","signatur":"div_le_iff₀ (hc : 0 < c) : b / c ≤ a"}]}]}""");
        Assert.Contains(search, static block => block.Title == "Mathlib-Suche");
        Assert.Contains(search, static block => block.Title == "Treffer" && block.Text.Contains("div_le_iff₀ (hc : 0 < c)", StringComparison.Ordinal));
        var probes = Show("""{"operation":"counterCheck","path":"work/lean/T.lean"}""",
            """{"success":true,"operation":"counterCheck","counterCheck":true,"verdict":"Befund: t Hypothese hB","counterChecks":[{"satz":"t","probe":"Hypothese","hypothese":"hB","ergebnis":"befund"}]}""");
        Assert.Contains(probes, static block => block.Title == "Befunde" && block.Text == "t: Hypothese hB");
        Assert.DoesNotContain(search.Concat(probes), static block => block.Title.Contains("nicht bestätigt", StringComparison.Ordinal));

        const string accepted = """{"success":true,"formalVerification":"KernelAccepted","lean":{"operation":"check","formalVerification":"KernelAccepted",""";
        Assert.Contains(Show("""{"source":"theorem v1 : 1 = 1 := rfl"}""", accepted + "\"draft\":true}}"), static block => block.Title == "Lean-Beweis · Entwurf kompiliert");
        var file = Show("""{"path":"work/lean/T.lean"}""", accepted + "\"gegenproben\":{\"befunde\":[],\"fazit\":\"Ohne Befund.\"}}}");
        Assert.Contains(file, static block => block.Title == "Lean-Beweis · Erfolgreich");
        Assert.Contains(file, static block => block.Title == "Gegenproben" && block.Text == "Ohne Befund.");
    }

    /// <summary>The check harness itself, with a stand-in compiler that prints real Lean 4.30 messages.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HarnessReportsErrorsBySourceLineAndTreatsStyleWarningsAsConfigured(bool allowStyleWarnings)
    {
        var python = Pythons.FirstOrDefault(static name => Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
            .Any(folder => File.Exists(Path.Combine(folder, name + (OperatingSystem.IsWindows() ? ".exe" : "")))));
        if (python is null) return;
        var root = Path.Combine(Path.GetTempPath(), "missum-lean-feedback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Lines of the audit copy are two below the source (import Lean, import Std).
            var compiler = Path.Combine(root, "fakelean.py");
            await File.WriteAllTextAsync(compiler, """
                import sys
                if "--version" in sys.argv:
                    print("Lean (version 4.30.0, fake)"); sys.exit(0)
                path = sys.argv[-1]
                mode = open(path, encoding="utf-8").read()
                print(path + ":5:11: warning: This simp argument is unused:\n  mul_comm\n\nNote: This linter can be disabled with `set_option linter.unusedSimpArgs false`")
                if "zweiter" in mode:
                    print(path + ":10:2: error: Tactic `rewrite` failed: Did not find an occurrence of the pattern\n  x / x\nin the target expression\n  (fun u => u / x) x = 1\n\nx : ℝ\n⊢ (fun u => u / x) x = 1")
                    print(path + ":12:20: warning: unused variable `hu`\n\nNote: This linter can be disabled with `set_option linter.unusedVariables false`")
                print(path + ':1:0: info: MISSUM_AXIOM_AUDIT:{"proofs":[{"declaration":"erster","statement":"True","axioms":["propext"]}]}')
                sys.exit(1 if "zweiter" in mode else 0)
                """.Replace("                ", ""));
            var launcher = Path.Combine(root, OperatingSystem.IsWindows() ? "lean.cmd" : "lean.sh");
            await File.WriteAllTextAsync(launcher, OperatingSystem.IsWindows()
                ? "@\"" + python + "\" \"" + compiler + "\" %*\r\n" : "#!/bin/sh\nexec " + python + " '" + compiler + "' \"$@\"\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            async Task<JsonElement> Check(string source)
            {
                var script = Path.Combine(root, "check-" + Guid.NewGuid().ToString("N") + ".py");
                await File.WriteAllTextAsync(script, LeanProofHarness.CreateScript(JsonSerializer.SerializeToElement(new
                {
                    projectId = "research-test", operation = "check", source, useMathlib = false, allowStyleWarnings, skill = "MISSUM_LEAN_BEWEIS_SKILL_V3",
                })));
                var start = new ProcessStartInfo(python) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                start.ArgumentList.Add(script);
                start.Environment["MISSUM_LEAN_COMPILER"] = launcher;
                start.Environment["PYTHONIOENCODING"] = "utf-8";
                using var process = Process.Start(start)!;
                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(output.TrimStart().StartsWith('{'), output + error);
                return JsonSerializer.Deserialize<JsonElement>(output);
            }

            // Only a style warning: accepted with a hint, or an error when the switch is off.
            var styleOnly = await Check("theorem erster (a b : Nat) (h : a = b) : a + 0 = b := by\n  skip\n  simp [h, mul_comm]\n");
            Assert.Equal("MISSUM_LEAN_BEWEIS_SKILL_V3", styleOnly.GetProperty("skill").GetString());
            Assert.Equal(allowStyleWarnings, styleOnly.GetProperty("success").GetBoolean());
            if (allowStyleWarnings)
            {
                Assert.Equal("KernelAccepted", styleOnly.GetProperty("formalVerification").GetString());
                Assert.Contains("line 3: This simp argument is unused: mul_comm", styleOnly.GetProperty("styleHints")[0].GetString());
            }
            else
            {
                var only = Assert.Single(styleOnly.GetProperty("errors").EnumerateArray());
                Assert.Equal("linter.unusedSimpArgs", only.GetProperty("warning").GetString());
                Assert.Equal("simp [h, mul_comm]", only.GetProperty("source").GetString());
            }

            // A real error and an unused hypothesis always fail; each entry names its source line and theorem.
            var failed = await Check("theorem erster (a b : Nat) (h : a = b) : a + 0 = b := by\n  skip\n  simp [h, mul_comm]\n\n"
                + "theorem zweiter (x : Nat) : x = x := by\n  skip\n  skip\n  rw [foo]\n\ntheorem dritter (a : Nat) (hu : a = a) : a = a := rfl\n");
            Assert.False(failed.GetProperty("success").GetBoolean());
            var errors = failed.GetProperty("errors").EnumerateArray().ToArray();
            Assert.Equal(allowStyleWarnings ? 2 : 3, failed.GetProperty("errorCount").GetInt32());
            var rewrite = Assert.Single(errors, static error => error.GetProperty("line").GetInt32() == 8);
            Assert.Equal("rw [foo]", rewrite.GetProperty("source").GetString());
            Assert.Equal("zweiter", rewrite.GetProperty("theorem").GetString());
            Assert.EndsWith("⊢ (fun u => u / x) x = 1", rewrite.GetProperty("message").GetString());
            var unused = Assert.Single(errors, static error => error.GetProperty("line").GetInt32() == 10);
            Assert.Equal("linter.unusedVariables", unused.GetProperty("warning").GetString());
            Assert.Equal("dritter", unused.GetProperty("theorem").GetString());
            Assert.Equal(allowStyleWarnings ? ["erster"] : [], failed.GetProperty("theoremsWithoutErrors").EnumerateArray().Select(static name => name.GetString()).ToArray());
            Assert.False(failed.TryGetProperty("stdout", out _));

            // A rejected character names its place before the compiler runs.
            var rejected = await Check("theorem t : True := trivial\n-- Punkt #3\n");
            Assert.Contains("'#' in line 2, column 10", rejected.GetProperty("message").GetString());
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
