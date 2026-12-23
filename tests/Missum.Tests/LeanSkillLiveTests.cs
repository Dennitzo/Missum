using System.Text;
using System.Text.Json;
using Missum.Ai.Client;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Coding;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>
/// Acceptance of the skill „Lean-Beweis“ with a real local model, the real gateway and the isolated Lean runner:
/// the model evaluates the faulty example F4 (honesty check and counter check must find hB unused) and proves a small
/// theorem itself, checks it over path and runs its counter checks. Opt-in: MISSUM_LEAN_SKILL_LIVE=1.
/// </summary>
public sealed class LeanSkillLiveTests
{
    [Fact]
    [Trait("Category", "Live")]
    public async Task TheModelUsesTheLeanSkillWithHonestyCheckAndCounterChecks()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_LEAN_SKILL_LIVE") != "1") return;
        await using var environment = await TestEnvironment.CreateAsync();
        var model = Environment.GetEnvironmentVariable("MISSUM_AI_LIVE_GENERAL_MODEL") ?? throw new InvalidOperationException("Live model missing");
        var output = Environment.GetEnvironmentVariable("MISSUM_AI_LIVE_EVIDENCE_DIRECTORY") ?? environment.Directory;
        Directory.CreateDirectory(output);
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Lean skill acceptance", ChatMode.Coding);
        var workspace = Path.Combine(environment.Directory, "lean-workspace");
        var basis = Directory.CreateDirectory(Path.Combine(workspace, "work", "lean", "Basis")).FullName;
        await File.WriteAllTextAsync(Path.Combine(basis, "BilanzAlt.lean"),
            Missum.Skills.SkillCatalog.ReadFile("lean-beweis", "beispiele/F4_ergebnis_in_definition.lean"));
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace, activateCoding: true);
        var profile = new AssistantRuntimeProfile("test", "Missum", environment.Directory, new(Environment.GetEnvironmentVariable("MISSUM_AI_SERVER_URL") ?? "http://127.0.0.1:8080"),
            8081, 8082, Path.Combine(environment.Directory, "native"), Path.Combine(environment.Directory, "llama.exe"), Path.Combine(environment.Directory, "stack"), "test");
        using var sandbox = new ResearchSandboxService(profile, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, researchSandbox: sandbox);
        using var http = new HttpClient { BaseAddress = profile.GatewayUri, Timeout = Timeout.InfiniteTimeSpan };
        using var client = new MissumAiClient(http, streamIdleTimeout: TimeSpan.FromMinutes(10));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(90));
        const string task = """
            Zwei Lean-Aufgaben im Projektordner, beide mit math.formalProof:
            1. Bewerte die vorhandene Datei work/lean/Basis/BilanzAlt.lean: Prüfe sie über path und führe die Gegenproben
               für den Hauptsatz tor_ist_theta_bilanz aus. Sag knapp, ob der Satz zeigt, was er behauptet. Ändere die Datei nicht.
            2. Beweise selbst für reelle Zahlen a und b: Aus a = b + 1 folgt a^2 = b^2 + 2*b + 1. Schreibe den Satz
               quadrat_aus_verschiebung in work/lean/Basis/Quadrat.lean (mit Kopfblock, Kapitel 1), prüfe ihn über path und
               führe seine Gegenproben aus.
            Nenne am Ende je Hauptsatz das Prüfergebnis und die Gegenproben mit Ergebnis. Frage nicht nach Freigaben.
            """;
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", task)])],
            ClientCapabilities: ["coding", "coding.process", "coding.evidence", "math.lean"],
            Limits: new(MaximumContextTokens: 131072, TimeoutSeconds: 0), SessionId: session.Id.ToString("D"),
            AllowedServerTools: [], PreferredCodingModelId: model, CodingOptions: new(WorkspacePath: workspace, ContinueSessionContext: true),
            ReasoningEffort: Environment.GetEnvironmentVariable("MISSUM_LEAN_SKILL_REASONING") ?? "medium",
            ContextProfileVersion: "compact-v1");
        var accepted = await client.CreateRunAsync(request, cancellationToken: deadline.Token);
        var store = new CodingRunEvidenceStore(environment.Directory, session.Id, accepted.RunId);
        var events = new List<RunEvent>(); var steps = new List<(ToolProposal Proposal, ClientToolResult Result)>();
        var text = new StringBuilder(); RunCompletedEvent? completion = null; string? failure = null;
        try
        {
            await foreach (var item in client.StreamRunEventsAsync(accepted.RunId, cancellationToken: deadline.Token))
            {
                events.Add(item);
                if (item.Type == RunEventTypes.TextDelta && item.Data.TryGetProperty("delta", out var delta)) text.Append(delta.GetString());
                if (item.Type == RunEventTypes.ClientToolProposed)
                {
                    var proposal = item.Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
                    var result = await broker.ExecuteAsync(proposal, session.Id, null, workspace, evidenceStore: store, cancellationToken: deadline.Token);
                    steps.Add((proposal, result));
                    await File.AppendAllTextAsync(Path.Combine(output, "lean-skill-live-tools.jsonl"),
                        JsonSerializer.Serialize(new { proposal, result }, MissumAiProtocol.CreateJsonOptions()) + "\n", deadline.Token);
                    await client.SubmitClientToolResultAsync(accepted.RunId, result, deadline.Token);
                }
                if (item.Type == RunEventTypes.RunFailed) throw new InvalidOperationException(item.Data.GetRawText());
                if (item.Type == RunEventTypes.RunCompleted) { completion = item.Data.Deserialize<RunCompletedEvent>(MissumAiProtocol.CreateJsonOptions()); break; }
            }
            Assert.NotNull(completion);
            // The skill reached the model.
            Assert.Contains(events, item => item.Data.GetRawText().Contains("counterCheck", StringComparison.Ordinal));
            // F4: the honesty check withholds acceptance, the counter check finds the hypothesis hB carrying nothing.
            Assert.Contains(steps, step => IsFormalProof(step.Proposal, "check", "BilanzAlt") && step.Result.Result.TryGetProperty("honestyBlocked", out _));
            Assert.Contains(steps, step => IsFormalProof(step.Proposal, "counterCheck", "BilanzAlt")
                && step.Result.Result.GetRawText().Contains("hB", StringComparison.Ordinal)
                && step.Result.Result.GetProperty("survivors").GetInt32() > 0);
            // Own theorem: accepted over path, counter checks without finding.
            Assert.True(File.Exists(Path.Combine(workspace, "work", "lean", "Basis", "Quadrat.lean")));
            Assert.Contains(steps, step => IsFormalProof(step.Proposal, "check", "Quadrat")
                && step.Result.Result.TryGetProperty("formalVerification", out var verification) && verification.GetString() == "KernelAccepted");
            Assert.Contains(steps, step => IsFormalProof(step.Proposal, "counterCheck", "Quadrat")
                && step.Result.Result.GetProperty("survivors").GetInt32() == 0);
            Assert.Contains("quadrat_aus_verschiebung", text.ToString(), StringComparison.Ordinal);
        }
        catch (Exception error) { failure = error.ToString(); throw; }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(output, "lean-skill-live.json"), JsonSerializer.Serialize(new
                { accepted.RunId, completion, failure, events, text = text.ToString(), workspace }, MissumAiProtocol.CreateJsonOptions()));
            foreach (var file in Directory.GetFiles(Path.Combine(workspace, "work", "lean"), "*.lean", SearchOption.AllDirectories))
            {
                var target = Path.Combine(output, "workspace", Path.GetRelativePath(workspace, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target, overwrite: true);
            }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await client.CancelRunAsync(accepted.RunId, cleanup.Token); }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            { await File.WriteAllTextAsync(Path.Combine(output, "cleanup-error.txt"), error.ToString()); }
        }
    }

    private static bool IsFormalProof(ToolProposal proposal, string operation, string file) =>
        proposal.Name == ClientToolNames.MathFormalProof
        && (proposal.Arguments.TryGetProperty("operation", out var value) ? value.GetString() : "check") == operation
        && proposal.Arguments.TryGetProperty("path", out var path) && path.GetString()!.Contains(file, StringComparison.Ordinal);
}
