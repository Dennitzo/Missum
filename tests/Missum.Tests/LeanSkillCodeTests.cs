using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.Skills;

namespace Missum.Tests;

/// <summary>
/// Every Lean block a model copies from the skill „Lean-Beweis“ goes through the pinned Lean with Mathlib. Needs the
/// local research runner image and is skipped where Docker or the image is missing (it never downloads anything).
/// </summary>
public sealed partial class LeanSkillCodeTests
{
    private const string Image = "missum-ai/research-runner:3";
    private static readonly string[] Files = ["SKILL.md", "referenzen/taktiken-und-namen.md"];

    [Fact]
    public async Task TheLeanBlocksOfTheSkillDoWhatTheSkillSays()
    {
        if (await RunAsync("docker", ["image", "inspect", "--format", "ok", Image], 15) is not { ExitCode: 0 }) return;
        var blocks = Files
            .SelectMany(static file => Block().Matches(SkillCatalog.ReadFile("lean-beweis", file).ReplaceLineEndings("\n")))
            .Select(static match => (Kind: match.Groups[1].Value.Trim(), Code: match.Groups[2].Value)).ToArray();
        Assert.True(blocks.Length > 8);
        // One file, one namespace per block, so equal theorem names do not collide.
        var source = new StringBuilder("import Mathlib\n");
        var ranges = new List<(int First, int Last, string Kind)>();
        for (var index = 0; index < blocks.Length; index++)
        {
            source.Append("namespace B").Append(index).Append('\n');
            var first = source.ToString().Count(static character => character == '\n') + 1;
            source.Append(blocks[index].Code.Replace("import Mathlib\n", "\n", StringComparison.Ordinal)).Append('\n');
            ranges.Add((first, source.ToString().Count(static character => character == '\n'), blocks[index].Kind));
            source.Append("end B").Append(index).Append('\n');
        }
        var folder = Directory.CreateTempSubdirectory("missum-lean-skill-code-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "Skill.lean"), source.ToString());
            var run = await RunAsync("docker", ["run", "--rm", "--network", "none", "-v", folder + ":/t:ro", "--entrypoint", "lean", Image,
                "--json", "-DautoImplicit=false", "-DmaxErrors=0", "/t/Skill.lean"], 240);
            Assert.NotNull(run);
            var messages = run.Value.Output.Split('\n').Where(static line => line.StartsWith('{')).Select(static line => JsonSerializer.Deserialize<JsonElement>(line))
                .Select(static message => (Line: message.GetProperty("pos").GetProperty("line").GetInt32(), Severity: message.GetProperty("severity").GetString(),
                    Text: message.GetProperty("data").GetString()!)).ToArray();
            foreach (var (first, last, kind) in ranges)
            {
                var own = messages.Where(message => message.Line >= first && message.Line <= last && message.Severity != "information").ToArray();
                var report = string.Join("\n---\n", own.Select(static message => message.Line + ": " + message.Text));
                if (kind.Length == 0) Assert.True(own.Length == 0, report);
                else if (kind == "offen") Assert.True(own.Length == 1 && own[0].Text.StartsWith("unsolved goals", StringComparison.Ordinal), report);
                else Assert.True(kind == "signatur" && own.Length == 2 && own[0].Text.StartsWith("unsolved goals", StringComparison.Ordinal)
                    && own[1].Text.Contains("Found a counter-example!", StringComparison.Ordinal), report);
            }
            Assert.True(messages.Length > 0, run.Value.Output + run.Value.Error);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task<(int ExitCode, string Output, string Error)?> RunAsync(string file, string[] arguments, int seconds)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    [GeneratedRegex("```lean([^\\n]*)\\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex Block();
}
