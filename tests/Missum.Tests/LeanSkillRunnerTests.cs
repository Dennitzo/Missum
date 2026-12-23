using System.Diagnostics;
using Missum.App.Services;
using Missum.Core.Research;

namespace Missum.Tests;

/// <summary>
/// The scripts of the skill „Lean-Beweis“ run unchanged: here in a stand-in for the research runner that executes
/// them with the local Python (the real runner is the isolated Docker container with the same work/ layout).
/// </summary>
public sealed class LeanSkillRunnerTests
{
    [Fact]
    public async Task TheHonestyCheckFindsTheResultHiddenInADefinitionAndStaysQuietForTheCorrectedFile()
    {
        if (LocalPython() is not { } python) return;
        var project = Directory.CreateTempSubdirectory("missum-lean-skill-").FullName;
        try
        {
            var lean = Directory.CreateDirectory(Path.Combine(project, "work", "lean", "Basis")).FullName;
            File.WriteAllText(Path.Combine(lean, "Falsch.lean"), Missum.Skills.SkillCatalog.ReadFile("lean-beweis", "beispiele/F4_ergebnis_in_definition.lean"));
            File.WriteAllText(Path.Combine(lean, "Richtig.lean"), Missum.Skills.SkillCatalog.ReadFile("lean-beweis", "beispiele/OK_berichtigt_GowdyBianchiBilanz.lean"));
            var runner = new LeanSkillRunner(new LocalSandbox(project, python));

            var wrong = await runner.CheckFileAsync("research-test", project, "work/lean/Basis/Falsch.lean", CancellationToken.None);
            Assert.NotNull(wrong);
            Assert.True(LeanSkillRunner.HasErrors(wrong));
            Assert.Contains(wrong!["funde"]!.AsArray(), item => item!["regel"]!.GetValue<string>() == "T3"
                && item["datei"]!.GetValue<string>() == "work/lean/Basis/Falsch.lean");
            Assert.Equal(2, wrong["warnungen"]!.GetValue<int>());

            var right = await runner.CheckFileAsync("research-test", project, "work/lean/Basis/Richtig.lean", CancellationToken.None);
            Assert.False(LeanSkillRunner.HasErrors(right));
            Assert.Equal(0, right!["warnungen"]!.GetValue<int>());
            // The scripts were copied unchanged into the runner's work folder.
            Assert.Equal(Missum.Skills.SkillCatalog.ReadFile("lean-beweis", "scripts/lean_ehrlichkeit.py"),
                File.ReadAllText(Path.Combine(project, "work", "generated", "skills", "lean-beweis", "scripts", "lean_ehrlichkeit.py")));

            // A file outside work/ is checked as a copy and reported under its own name.
            File.WriteAllText(Path.Combine(project, "Draussen.lean"), "theorem leer : True := trivial\n");
            var outside = await runner.CheckFileAsync("research-test", project, "Draussen.lean", CancellationToken.None);
            Assert.Contains(outside!["funde"]!.AsArray(), item => item!["regel"]!.GetValue<string>() == "T1"
                && item["datei"]!.GetValue<string>() == "Draussen.lean");
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    public async Task ThePublicationComparisonReportsOnlyRuleP1()
    {
        if (LocalPython() is not { } python) return;
        var project = Directory.CreateTempSubdirectory("missum-lean-skill-").FullName;
        try
        {
            var lean = Directory.CreateDirectory(Path.Combine(project, "work", "lean", "Basis")).FullName;
            File.WriteAllText(Path.Combine(lean, "Leer.lean"), "theorem leer : True := trivial\n");
            // Packages (.lake) and archives are never entered: their theorems are not the project's.
            var package = Directory.CreateDirectory(Path.Combine(project, "work", "lean", ".lake", "packages", "Fremd")).FullName;
            File.WriteAllText(Path.Combine(package, "Fremd.lean"), "theorem nur_im_paket : True := trivial\n");
            File.WriteAllText(Path.Combine(project, "Publikation.md"),
                "Beleg: `work/lean/Basis/Fehlt.lean`.\n\nSiehe `work/lean/Basis/Leer.lean` (`nur_im_paket`).\n");
            var findings = await new LeanSkillRunner(new LocalSandbox(project, python))
                .CheckPublicationAsync("research-test", project, CancellationToken.None);
            var all = findings!["funde"]!.AsArray();
            Assert.Equal(2, all.Count);
            Assert.All(all, item => Assert.Equal("P1", item!["regel"]!.GetValue<string>()));
            Assert.All(all, item => Assert.Equal("Publikation.md", item!["datei"]!.GetValue<string>()));
            Assert.Contains(all, item => item!["stufe"]!.GetValue<string>() == "FEHLER");
            Assert.Contains(all, item => item!["stufe"]!.GetValue<string>() == "HINWEIS"
                && item["text"]!.GetValue<string>().Contains("nicht deklariert", StringComparison.Ordinal));
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    public void AFailingOriginalMakesTheCounterCheckInvalidInsteadOfAFinding()
    {
        var invalid = LeanSkillRunner.Interpret(Run("""{"datei":"x","befunde":[{"satz":"leer","probe":"ORIGINAL","ergebnis":"besteht nicht","grund":"unsolved goals"}]}"""), "work/lean/X.lean");
        Assert.False(invalid["success"]!.GetValue<bool>());
        Assert.Equal(0, invalid["survivors"]!.GetValue<int>());
        Assert.Equal("leer", Assert.Single(invalid["invalidCounterChecks"]!.AsArray())!.GetValue<string>());
        Assert.Contains("Gegenprobe ungültig", invalid["verdict"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("Befund:", invalid["verdict"]!.GetValue<string>(), StringComparison.Ordinal);

        // A finding belongs to a valid counter check; no finding is a clean result; an undecided probe is named.
        var finding = LeanSkillRunner.Interpret(Run("""{"befunde":[{"satz":"t","probe":"Widerspruch","ergebnis":"ohne Befund"},{"satz":"t","probe":"Hypothese","hypothese":"hB","ergebnis":"befund"}]}"""), "f");
        Assert.True(finding["success"]!.GetValue<bool>());
        Assert.Equal(1, finding["survivors"]!.GetValue<int>());
        Assert.Contains("Befund: t Hypothese hB", finding["verdict"]!.GetValue<string>(), StringComparison.Ordinal);
        var clean = LeanSkillRunner.Interpret(Run("""{"befunde":[{"satz":"t","probe":"Widerspruch","ergebnis":"ohne Befund"}]}"""), "f");
        Assert.Contains("ohne Befund", clean["verdict"]!.GetValue<string>(), StringComparison.Ordinal);
        var unclear = LeanSkillRunner.Interpret(Run("""{"befunde":[{"satz":"t","probe":"Definition","ergebnis":"nicht geprüft"}]}"""), "f");
        Assert.True(unclear["success"]!.GetValue<bool>());
        Assert.Contains("Nicht geprüft: t Definition", unclear["verdict"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("ohne Befund", unclear["verdict"]!.GetValue<string>(), StringComparison.Ordinal);
        // Output that is not the script's JSON is no result.
        Assert.False(LeanSkillRunner.Interpret(Run("Kein passender Satz gefunden."), "f")["success"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnUnknownTheoremNameIsRejectedBeforeAnyLeanRun()
    {
        var project = Directory.CreateTempSubdirectory("missum-lean-skill-").FullName;
        try
        {
            var lean = Directory.CreateDirectory(Path.Combine(project, "work", "lean")).FullName;
            File.WriteAllText(Path.Combine(lean, "F4.lean"), Missum.Skills.SkillCatalog.ReadFile("lean-beweis", "beispiele/F4_ergebnis_in_definition.lean"));
            Assert.Contains("tor_ist_theta_bilanz", LeanSkillRunner.DeclaredTheorems(File.ReadAllText(Path.Combine(lean, "F4.lean"))));
            var sandbox = new LocalSandbox(project, "python");
            var result = await new LeanSkillRunner(sandbox).CounterCheckAsync("research-test", project, "work/lean/F4.lean",
                ["tor_ist_theta_bilanz", "erfundener_satz"], 300, CancellationToken.None);
            Assert.False(result["success"]!.GetValue<bool>());
            Assert.Equal("erfundener_satz", Assert.Single(result["unknownTheorems"]!.AsArray())!.GetValue<string>());
            Assert.Contains("„erfundener_satz“ gibt es in work/lean/F4.lean nicht", result["message"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("tor_ist_theta_bilanz", result["message"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal(0, sandbox.Runs);
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    /// <summary>The scripts test themselves against the example files of the skill (no Lean needed).</summary>
    [Fact]
    public async Task TheSkillScriptsPassTheirOwnSelfTest()
    {
        if (LocalPython() is not { } python) return;
        var folder = Directory.CreateTempSubdirectory("missum-lean-selftest-").FullName;
        try
        {
            foreach (var file in Missum.Skills.SkillCatalog.Get("lean-beweis").Files.Where(static file => file.StartsWith("scripts/", StringComparison.Ordinal)
                         || file.StartsWith("beispiele/", StringComparison.Ordinal)))
            {
                var target = Path.Combine(folder, "work", file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, Missum.Skills.SkillCatalog.ReadFile("lean-beweis", file));
            }
            var run = await new LocalSandbox(folder, python).RunPythonAsync("research-test", "scripts/selbsttest.py");
            Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static ResearchSandboxRunResult Run(string output) =>
        new("run", 0, false, output, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "python");

    private static string? LocalPython()
    {
        foreach (var candidate in new[] { "python", "py" })
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(candidate, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
                if (process is null) continue;
                process.WaitForExit(10_000);
                if (process.ExitCode == 0) return candidate;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return null;
    }

    /// <summary>A research runner stand-in: work/ of the project, scripts executed with the local Python.</summary>
    private sealed class LocalSandbox(string project, string python) : IResearchSandboxService
    {
        private string Work => Path.Combine(project, "work");

        public int Runs { get; private set; }

        public Task<ResearchSandboxLayout> EnsureProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResearchSandboxLayout(projectId, project, Path.Combine(project, "inputs"), Work, "", "", "", "", "", "",
                DateTimeOffset.UtcNow, "ready"));

        public Task<ResearchSandboxRuntimeStatus> PrepareRuntimeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResearchSandboxRuntimeStatus(true, "ready"));

        public async Task<ResearchSandboxFileChange> WriteTextAsync(string projectId, string relativePath, string content, CancellationToken cancellationToken = default)
        {
            var target = Path.Combine(Work, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, content, cancellationToken);
            return new ResearchSandboxFileChange("x", relativePath, null, "y", true);
        }

        public async Task<ResearchSandboxRunResult> RunPythonAsync(string projectId, string relativeScriptPath, IReadOnlyList<string>? arguments = null,
            int timeoutSeconds = 7200, string? relativeWorkingDirectory = null, ResearchExecutionProfile executionProfile = ResearchExecutionProfile.General,
            CancellationToken cancellationToken = default)
        {
            Runs++;
            var start = new ProcessStartInfo(python) { WorkingDirectory = Work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add("-X"); start.ArgumentList.Add("utf8");
            start.ArgumentList.Add(relativeScriptPath);
            foreach (var argument in arguments ?? []) start.ArgumentList.Add(argument);
            start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            // The runner is Linux: paths in the output use '/'.
            return new ResearchSandboxRunResult("run", process.ExitCode, false, output.Replace("\\\\", "/", StringComparison.Ordinal), error,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "python");
        }

        public Task RestoreChangeSetAsync(string projectId, string changeSetId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> ArchiveProjectAsync(string projectId, CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task RestoreProjectAsync(string projectId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
