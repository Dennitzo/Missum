using System.Collections.Concurrent;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Coding;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>Background processes: complete outputs, bounded live tails, heartbeats, stops, receipts and the running list.</summary>
public sealed class BackgroundProcessTests : IDisposable
{
    private static readonly string[] DetachableTools =
    [
        ClientToolNames.CodingCommand, ClientToolNames.MathFormalProof, ClientToolNames.MathSymbolic, ClientToolNames.MathNumeric,
        ClientToolNames.MathSmt, ClientToolNames.ResearchCodeExecute, ClientToolNames.ResearchCodeTest,
        ClientToolNames.ResearchCodeBenchmark, ClientToolNames.SciencePublicationBuild,
        BackgroundProcessTools.ImageTool,
    ];
    private static readonly string[] DotnetTestArguments = ["test", "My Project.sln", "--filter", "Name~A"];
    private static readonly string[] ScriptArguments = ["-File", "my script.ps1"];
    private static readonly long[] FirstThreeRevisions = [1, 2, 3];
    private static readonly string[] CommandAndProof = ["cmd", "lean"];
    private static readonly string[] ProofOnly = ["lean"];
    private static readonly string[] ParentCommandOnly = ["parent-cmd"];
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "missum-background-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_temporary)) Directory.Delete(_temporary, recursive: true);
    }

    [Fact]
    public void AllDetachableToolsAndOnlyThoseAreBackgroundProcesses()
    {
        Assert.All(DetachableTools, tool => Assert.True(BackgroundProcessTools.IsDetachable(tool), tool));
        Assert.Equal(DetachableTools.Length, BackgroundProcessTools.Names.Count);
        foreach (var other in new[] { "process.status", "process.output", "process.stop", ClientToolNames.CodingRead, "web.search", null })
            Assert.False(BackgroundProcessTools.IsDetachable(other));
    }

    [Fact]
    public void CommandOutputBufferKeepsTheCompleteStreamAndCopiesTheLiveTailOnlyOnChange()
    {
        var buffer = CommandOutputBuffer.Complete(liveTailCharacters: 10);
        buffer.Append("0123456789ABCDEF");
        var first = buffer.Live();
        Assert.Equal("6789ABCDEF", first.Text);
        Assert.True(first.Truncated);
        // Repeated progress ticks without new output reuse the same snapshot instead of copying again.
        Assert.Same(first.Text, buffer.Live().Text);
        Assert.Equal(1, buffer.LiveCopies);
        buffer.Append("GH");
        Assert.Equal("89ABCDEFGH", buffer.Live().Text);
        Assert.Equal(2, buffer.LiveCopies);
        Assert.Equal(("0123456789ABCDEFGH", false), buffer.Final());
        Assert.Equal(18, buffer.TotalCharacters);

        var large = CommandOutputBuffer.Complete();
        var chunk = new string('z', 2_048);
        for (var index = 0; index < 100; index++) large.Append(chunk);
        large.Append("END");
        var live = large.Live();
        Assert.Equal(BackgroundProcessTools.MaximumProgressStreamCharacters, live.Text.Length);
        Assert.EndsWith("END", live.Text, StringComparison.Ordinal);
        Assert.Equal(204_803, large.Final().Text.Length);
        Assert.False(large.Final().Truncated);

        var emoji = CommandOutputBuffer.Complete(liveTailCharacters: 1);
        emoji.Append("ab😀");
        Assert.DoesNotContain(emoji.Live().Text, character => char.IsSurrogate(character));
        Assert.Equal("ab😀", emoji.Final().Text);
    }

    [Fact]
    public void HelperProcessBufferStillKeepsABoundedHeadAndTail()
    {
        var buffer = CommandOutputBuffer.HeadAndTail(60);
        buffer.Append("HEAD" + new string('x', 200) + "TAIL");
        var (text, truncated) = buffer.Final();
        Assert.True(truncated);
        Assert.StartsWith("HEAD", text, StringComparison.Ordinal);
        Assert.EndsWith("TAIL", text, StringComparison.Ordinal);
        Assert.Contains("gekürzt", text, StringComparison.Ordinal);
        Assert.True(text.Length <= 60);
    }

    [Fact]
    public void LimitsAllowCompleteOutputsToPersist()
    {
        Assert.Equal(64L * 1024 * 1024, CodingRunEvidenceStore.MaximumStepBytes);
        Assert.Equal(2L * 1024 * 1024 * 1024, CodingRunEvidenceStore.MaximumRunBytes);
        Assert.Equal(64 * 1024 * 1024, AssistantToolStep.MaximumDetailCharacters);
        Assert.Equal(64 * 1024 * 1024, AssistantToolStep.MaximumStructuredJsonCharacters);
        Assert.Equal(64 * 1024 * 1024, ResearchSandboxService.MaximumOutputCharacters);
    }

    [Fact]
    public async Task CompleteCommandReceiptLargerThanTheFormerStepLimitPersistsUnchanged()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Vollständige Prozessausgabe");
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Ergebnis", MessageStatus.Completed);
        var stdout = "BEGIN" + new string('o', 3 * 1024 * 1024) + "END";
        var output = JsonSerializer.Serialize(new { success = true, exitCode = 0, stdout, stderr = "", truncated = false });
        await chats.SaveToolStepAsync(message.Id, new AssistantToolStep("command", ClientToolNames.CodingCommand, "completed",
            OutputJson: output));
        var snapshot = await environment.Get<IConversationSnapshotRepository>().GetAsync(session.Id);
        var stored = Assert.Single(Assert.Single(snapshot!.Messages).ToolSteps!);
        using var document = JsonDocument.Parse(stored.OutputJson!);
        Assert.Equal(stdout, document.RootElement.GetProperty("stdout").GetString());
    }

    [Fact]
    public void OversizedReceiptIsShortenedForStorageAndStaysValidJson()
    {
        var json = JsonSerializer.Serialize(new { stdout = "HEAD" + new string('a', 50_000) + "TAIL", stderr = "short", exitCode = 0 });
        var fitted = ToolStepStorage.FitJson(json, 20_000)!;
        Assert.True(fitted.Length <= 20_000);
        using var document = JsonDocument.Parse(fitted);
        Assert.True(document.RootElement.GetProperty("storageTruncated").GetBoolean());
        Assert.StartsWith("HEAD", document.RootElement.GetProperty("stdout").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("TAIL", document.RootElement.GetProperty("stdout").GetString(), StringComparison.Ordinal);
        Assert.Equal("short", document.RootElement.GetProperty("stderr").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("exitCode").GetInt32());
        const string small = "{\"a\":1}";
        Assert.Same(small, ToolStepStorage.FitJson(small, 20_000));
        var step = new AssistantToolStep("s", ClientToolNames.CodingCommand, "completed", "detail", OutputJson: small);
        Assert.Same(step, ToolStepStorage.Fit(step));
        Assert.Equal(1_000, ToolStepStorage.FitText(new string('d', 5_000), 1_000)!.Length);
    }

    [Fact]
    public async Task EvidenceKeepsTheFinalResultOfATwoProcessLeanRun()
    {
        var store = new CodingRunEvidenceStore(Path.Combine(_temporary, "data"), Guid.NewGuid(), "run-lean");
        string id;
        using (var capture = store.BeginStep("lean-proof", ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { projectId = "p" })))
        {
            id = capture.Reference.EvidenceId;
            capture.Append("stdout", "PREPARE");
            capture.SetResult(JsonSerializer.SerializeToElement(new { phase = "prepare", success = true }));
            capture.Append("stdout", "CHECK");
            capture.SetResult(JsonSerializer.SerializeToElement(new { phase = "check", success = true }));
            capture.SetResult(JsonSerializer.SerializeToElement(new { formalVerification = "KernelAccepted" }));
        }
        Assert.Equal("{\"formalVerification\":\"KernelAccepted\"}", (await store.ReadOutputAsync(id, "result")).Text);
        Assert.Equal("PREPARECHECK", (await store.ReadOutputAsync(id)).Text);
        // A repeated journal record does not replace the stored final receipt.
        await store.RecordAsync("lean-proof", ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { }),
            JsonSerializer.SerializeToElement(new { phase = "replayed" }));
        Assert.Equal("{\"formalVerification\":\"KernelAccepted\"}", (await store.ReadOutputAsync(id, "result")).Text);
    }

    [Fact]
    public async Task HeartbeatReachesTheGatewayWithoutOutputAndAStopEndsOnlyThisTool()
    {
        var uploads = new ConcurrentQueue<ClientToolProgress>();
        await using var monitor = new BackgroundProcessMonitor("proof-1", ClientToolNames.MathFormalProof, (progress, _) =>
        {
            uploads.Enqueue(progress);
            var stop = uploads.Count >= 3;
            return Task.FromResult(new ClientToolProgressResponse(stop, stop ? "Der Beweis läuft zu lange." : null));
        }, interval: TimeSpan.FromMilliseconds(100), firstUpload: TimeSpan.Zero);
        monitor.Start(CancellationToken.None);
        await Task.Delay(Timeout.InfiniteTimeSpan, monitor.StopToken).ContinueWith(static _ => { }, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(monitor.StopRequested);
        var sent = uploads.ToArray();
        Assert.Equal(3, sent.Length);
        Assert.Equal(FirstThreeRevisions, sent.Select(progress => progress.Revision));
        Assert.All(sent, progress =>
        {
            Assert.Equal("proof-1", progress.ProposalId);
            Assert.Empty(progress.Stdout);
            Assert.Empty(progress.Stderr);
            Assert.False(progress.Truncated);
            Assert.Null(progress.ProcessId);
        });
        Assert.True(sent.Zip(sent.Skip(1)).All(pair => pair.Second.ElapsedMilliseconds >= pair.First.ElapsedMilliseconds));
        var stopped = monitor.StoppedResult();
        Assert.Equal("failed", stopped.Status);
        Assert.Equal(BackgroundProcessMonitor.ToolStoppedErrorCode, stopped.ErrorCode);
        Assert.Equal("Der Beweis läuft zu lange.", stopped.Message);
        Assert.True(stopped.Result.GetProperty("supervisionStopped").GetBoolean());
        Assert.False(stopped.Result.GetProperty("outputComplete").GetBoolean());
        Assert.Equal(ClientToolNames.MathFormalProof, stopped.Result.GetProperty("tool").GetString());
        Assert.Equal("failed", MissumAiAssistantService.GetToolResultStatus(stopped));
    }

    [Fact]
    public async Task ProgressCarriesBoundedTailsAndCommandStopsKeepTheirCompatibleReceipt()
    {
        ClientToolProgress? sent = null;
        await using var monitor = new BackgroundProcessMonitor("command-1", ClientToolNames.CodingCommand, (progress, _) =>
        {
            sent = progress;
            return Task.FromResult(new ClientToolProgressResponse(true));
        }, interval: TimeSpan.FromMinutes(1), firstUpload: TimeSpan.Zero);
        var stdout = "HEAD" + new string('o', 100_000) + "OUT_TAIL";
        monitor.Observe(new CodingCommandProgress(stdout, new string('e', 70_000) + "ERR_TAIL", false, 1_000,
            ProcessId: 42, LastOutputElapsedMilliseconds: 900, OutputCharacters: 170_012));
        await monitor.UploadIfDueAsync(CancellationToken.None);
        Assert.NotNull(sent);
        Assert.Equal(BackgroundProcessTools.MaximumProgressStreamCharacters, sent.Stdout.Length);
        Assert.Equal(BackgroundProcessTools.MaximumProgressStreamCharacters, sent.Stderr.Length);
        Assert.EndsWith("OUT_TAIL", sent.Stdout, StringComparison.Ordinal);
        Assert.EndsWith("ERR_TAIL", sent.Stderr, StringComparison.Ordinal);
        Assert.True(sent.Truncated);
        Assert.Equal(42, sent.ProcessId);
        Assert.InRange(sent.LastOutputElapsedMilliseconds!.Value, 0, sent.ElapsedMilliseconds);
        Assert.True(monitor.StopRequested);
        var stopped = monitor.StoppedResult();
        Assert.Equal(BackgroundProcessMonitor.CommandStoppedErrorCode, stopped.ErrorCode);
        Assert.Equal(BackgroundProcessMonitor.CommandStoppedReason, stopped.Message);
        Assert.Equal(stdout, stopped.Result.GetProperty("stdout").GetString());
        Assert.True(stopped.Result.GetProperty("processExitVerified").GetBoolean());
    }

    [Fact]
    public async Task TheUserStopsOneProcessAndTheReceiptNamesTheUser()
    {
        await using var monitor = new BackgroundProcessMonitor("server-1", ClientToolNames.CodingCommand,
            (_, _) => Task.FromResult(new ClientToolProgressResponse(true, "Grund des Gateways")), interval: TimeSpan.FromMinutes(1));
        monitor.Observe(new CodingCommandProgress("Server läuft", "", false, 1_000));
        await monitor.StopByUserAsync();
        await monitor.UploadIfDueAsync(CancellationToken.None);

        Assert.True(monitor.StopToken.IsCancellationRequested);
        var stopped = monitor.StoppedResult();
        Assert.Equal(BackgroundProcessMonitor.UserStoppedReason, stopped.Message);
        Assert.True(stopped.Result.GetProperty("stoppedByUser").GetBoolean());
        Assert.Equal("Server läuft", stopped.Result.GetProperty("stdout").GetString());

        await monitor.DisposeAsync();
        await monitor.StopByUserAsync();
    }

    [Fact]
    public async Task SeveralProcessesOfOneToolKeepAStableIdentityAndMonitoringOutagesAreDeferred()
    {
        var deferred = new List<Exception>();
        await using var monitor = new BackgroundProcessMonitor("lean-2", ClientToolNames.MathFormalProof,
            (_, _) => throw new HttpRequestException("Gateway nicht erreichbar"), deferred.Add,
            interval: TimeSpan.FromMinutes(1), firstUpload: TimeSpan.Zero);
        monitor.Observe(new CodingCommandProgress("prepare", "", false, 500, ProcessId: 11));
        var first = monitor.CreateProgress();
        monitor.Observe(new CodingCommandProgress("check", "", false, 100, ProcessId: 12));
        var second = monitor.CreateProgress();
        Assert.Equal(11, first.ProcessId);
        Assert.Null(second.ProcessId);
        Assert.True(second.Revision > first.Revision);
        Assert.True(second.ElapsedMilliseconds >= first.ElapsedMilliseconds);
        await monitor.UploadIfDueAsync(CancellationToken.None);
        Assert.IsType<HttpRequestException>(Assert.Single(deferred));
        Assert.False(monitor.StopRequested);
    }

    [Fact]
    public void CommandReceiptShowsTheCommandFirstThenFactsAndReadableOutput()
    {
        var input = JsonSerializer.SerializeToElement(new { executable = "dotnet", arguments = DotnetTestArguments, workingDirectory = "src", timeoutSeconds = 600 });
        var output = JsonSerializer.SerializeToElement(new
        {
            success = true, exitCode = 0, timedOut = false, stdout = "Zeile 1\nZeile 2\n", stderr = "", truncated = false,
            elapsedMilliseconds = 4_200, executable = "dotnet", workingDirectory = @"C:\Projekt\src", toolStatus = "completed",
            partial = false, evidence = new { evidenceId = "ev-0123", storedBytes = 10 },
        });
        var blocks = NativeToolResultFormatter.Receipt(ClientToolNames.CodingCommand, input, output, "completed",
            detail: "Prozessaufruf:\n```json\n{\"executable\":\"dotnet\"}\n```").ToArray();
        Assert.Equal("Befehl", blocks[0].Title);
        Assert.Equal("dotnet test \"My Project.sln\" --filter Name~A", blocks[0].Text);
        Assert.Equal("Status", blocks[1].Title);
        Assert.Contains("Exit-Code: 0", blocks[1].Text, StringComparison.Ordinal);
        Assert.Contains("Dauer: ", blocks[1].Text, StringComparison.Ordinal);
        Assert.Contains("Zeitlimit: 600 s", blocks[1].Text, StringComparison.Ordinal);
        Assert.Contains("Arbeitsordner: src", blocks[1].Text, StringComparison.Ordinal);
        var stdout = Assert.Single(blocks, block => block.Title == "Ausgabe");
        Assert.Equal("Zeile 1\nZeile 2\n", stdout.Text);
        Assert.Equal("text", stdout.Language);
        Assert.Equal(NativeToolResultFormatter.NoOutputText, Assert.Single(blocks, block => block.Title == "Fehlerausgabe").Text);
        Assert.Equal(4, blocks.Length);
        Assert.DoesNotContain(blocks, block => block.Text.Contains("```", StringComparison.Ordinal)
            || block.Text.TrimStart().StartsWith('{') || block.Text.Contains("ev-0123", StringComparison.Ordinal));
    }

    [Fact]
    public void RunningAndStoppedCommandsStayReadable()
    {
        var input = JsonSerializer.SerializeToElement(new { executable = "powershell.exe", arguments = ScriptArguments });
        var running = NativeToolResultFormatter.Receipt(ClientToolNames.CodingCommand, input, JsonSerializer.SerializeToElement(new
        {
            stdout = "", stderr = "Warnung", elapsedMilliseconds = 65_000, truncated = true, phase = "running", partial = true, processId = 7,
        }), "running").ToArray();
        Assert.Equal("powershell.exe -File \"my script.ps1\"", running[0].Text);
        Assert.StartsWith("läuft …", running[1].Text, StringComparison.Ordinal);
        Assert.Contains("bisher 1:05 min", running[1].Text, StringComparison.Ordinal);
        Assert.Equal(NativeToolResultFormatter.NoOutputYetText, Assert.Single(running, block => block.Title == "Ausgabe").Text);
        Assert.Equal("Warnung", Assert.Single(running, block => block.Title == "Fehlerausgabe").Text);
        Assert.Equal(NativeToolResultFormatter.LiveTailText, Assert.Single(running, block => block.Title == "Hinweis").Text);
        Assert.DoesNotContain(running, block => block.Text.Contains("Exit-Code", StringComparison.Ordinal));

        var stopped = NativeToolResultFormatter.Receipt(ClientToolNames.CodingCommand, input, JsonSerializer.SerializeToElement(new
        {
            success = false, cancelled = true, supervisionStopped = true, exitCode = (int?)null, reason = "Kein Fortschritt seit zehn Minuten.",
            stdout = "letzte Zeile", stderr = "", truncated = false, elapsedMilliseconds = 600_000, toolStatus = "failed",
            errorCode = BackgroundProcessMonitor.CommandStoppedErrorCode,
        }), "failed").ToArray();
        Assert.Contains("von der Prozessüberwachung gestoppt", stopped[1].Text, StringComparison.Ordinal);
        Assert.Equal("Kein Fortschritt seit zehn Minuten.", Assert.Single(stopped, block => block.Title == "Meldung").Text);
        Assert.Equal("letzte Zeile", Assert.Single(stopped, block => block.Title == "Ausgabe").Text);
    }

    [Fact]
    public void ScientificProcessReceiptShowsTheGeneratedCommandAndItsRunWithoutJson()
    {
        var output = JsonSerializer.SerializeToElement(new
        {
            success = true, generatedSource = ".assistant/research/p/generated/exp-1.py", toolchain = "python",
            manifestPath = "manifest.json", resourceLimits = new { maximumJobMemoryBytes = 1 },
            runs = new[] { new { success = true, exitCode = 0, stdout = "{\"result\":\"3.14159\"}", stderr = "", elapsedMilliseconds = 120, truncated = false } },
        });
        var blocks = NativeToolResultFormatter.Receipt(ClientToolNames.MathNumeric,
            JsonSerializer.SerializeToElement(new { projectId = "p", expression = "pi", precision = 6 }), output, "completed").ToArray();
        Assert.Equal("Befehl", blocks[0].Title);
        Assert.Equal("python .assistant/research/p/generated/exp-1.py", blocks[0].Text);
        Assert.Contains("Exit-Code: 0", blocks[1].Text, StringComparison.Ordinal);
        Assert.Contains(blocks, block => block.Text == "3.14159");
        Assert.DoesNotContain(blocks, block => block.Text.Contains('{') || block.Text.Contains("maximumJobMemoryBytes", StringComparison.Ordinal));
    }

    [Fact]
    public void CommandDetailTextIsReadableWithoutJsonBlocks()
    {
        var proposal = new ToolProposal("command", "run", ClientToolNames.CodingCommand,
            JsonSerializer.SerializeToElement(new { executable = "powershell.exe", arguments = ScriptArguments, timeoutSeconds = 30 }),
            ToolRiskClass.Process, "Skript ausführen", DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal("Befehl: powershell.exe -File \"my script.ps1\"\nArbeitsordner: . (ausgewähltes Projekt)\nZeitlimit: 30 s",
            MissumAiAssistantService.FormatToolInputDetail(proposal));
        var result = MissumAiAssistantService.FormatToolResultDetail(JsonSerializer.SerializeToElement(new
        {
            success = false, exitCode = 2, timedOut = false, stdout = "", stderr = "boom", truncated = false, elapsedMilliseconds = 12,
            executable = "powershell.exe", evidence = new { evidenceId = "ev-1" },
        }));
        Assert.StartsWith("Exit-Code: **2** · Dauer: 12 ms\n\n", result, StringComparison.Ordinal);
        Assert.Contains("Ausgabe (stdout):\nKeine Ausgabe.", result, StringComparison.Ordinal);
        Assert.Contains("Fehlerausgabe (stderr):\n```text\nboom\n```", result, StringComparison.Ordinal);
        Assert.Contains("Prozessdaten:\nErfolgreich: nein\nProgramm: powershell.exe\nBeleg · Belegkennung: ev-1", result, StringComparison.Ordinal);
        Assert.DoesNotContain("```json", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Zeitlimit erreicht", result, StringComparison.Ordinal);
        Assert.DoesNotContain("gekürzt", result, StringComparison.Ordinal);
    }

    [Fact]
    public void FinalScientificReceiptDropsTheLastLiveTailOnceTheCompleteRunsArrive()
    {
        var progress = new CodingCommandProgress("partial tail", "err tail", true, 900, ProcessId: 7);
        var result = new ClientToolResult("proof", "completed", JsonSerializer.SerializeToElement(new
        {
            success = true, runs = new[] { new { exitCode = 0, stdout = "COMPLETE", stderr = "" } },
        }));
        using var document = JsonDocument.Parse(MissumAiAssistantService.SerializeClientToolOutput(result, null, progress));
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("stdout", out _));
        Assert.False(root.TryGetProperty("phase", out _));
        Assert.False(root.TryGetProperty("processId", out _));
        Assert.Equal("COMPLETE", root.GetProperty("runs")[0].GetProperty("stdout").GetString());
        Assert.Equal("completed", root.GetProperty("toolStatus").GetString());
    }

    [Fact]
    public void InterruptedBackgroundToolKeepsItsLastPartialOutput()
    {
        var step = new AssistantToolStep("proof", ClientToolNames.MathFormalProof, "running", "Eingabe");
        var terminal = MissumAiAssistantService.CompleteOpenToolStep(step, "interrupted", new("LEAN-PARTIAL", "", false, 1_500));
        Assert.Equal("interrupted", terminal.Status);
        Assert.Contains("LEAN-PARTIAL", terminal.Detail, StringComparison.Ordinal);
        Assert.Contains("kein abschließender Prozessstatus", terminal.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void RunningProcessListContainsOnlyRunningBackgroundStepsAndDropsFinishedOnes()
    {
        var session = Guid.NewGuid();
        var start = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var list = new BackgroundProcessList();
        Assert.True(list.Observe(session, "message", Step("cmd", ClientToolNames.CodingCommand, "running", start, "dotnet test Missum.sln")));
        Assert.False(list.Observe(session, "message", Step("read", ClientToolNames.CodingRead, "running", start)));
        Assert.False(list.Observe(session, "message", Step("status", "process.status", "running", start)));
        Assert.False(list.Observe(session, "message", Step("done", ClientToolNames.MathSmt, "completed", start)));
        Assert.True(list.Observe(session, "message", Step("lean", ClientToolNames.MathFormalProof, "running", start.AddSeconds(5), "proofs/A.lean")));
        Assert.True(list.Observe(Guid.NewGuid(), "other", Step("foreign", ClientToolNames.CodingCommand, "running", start)));

        var running = list.Running(session);
        Assert.Equal(CommandAndProof, running.Select(entry => entry.StepId));
        Assert.Equal("Befehl: dotnet test Missum.sln", running[0].Title);
        Assert.Equal("Lean-Beweis prüfen: proofs/A.lean", running[1].Title);
        Assert.Equal("läuft seit 3:12", running[0].StatusText(start.AddMinutes(3).AddSeconds(12)));

        // Live progress of the same step keeps one row; completion removes it at once.
        Assert.False(list.Observe(session, "message", Step("cmd", ClientToolNames.CodingCommand, "running", start, "dotnet test Missum.sln")));
        Assert.True(list.Observe(session, "message", Step("cmd", ClientToolNames.CodingCommand, "completed", start.AddMinutes(4))));
        Assert.Equal(ProofOnly, list.Running(session).Select(entry => entry.StepId));
        // An older snapshot read can never bring the finished process back.
        Assert.False(list.Observe(session, "message", Step("cmd", ClientToolNames.CodingCommand, "running", start.AddMinutes(1))));
        Assert.True(list.Observe(session, "message", Step("lean", ClientToolNames.MathFormalProof, "failed", start.AddMinutes(5))));
        Assert.Empty(list.Running(session));
    }

    [Fact]
    public void AnImageShowsItsNameSizeAndHowFarItIs()
    {
        var session = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var list = new BackgroundProcessList();
        JsonElement Image(string status, DateTimeOffset at, string? progress) => JsonSerializer.SerializeToElement(new
        {
            id = "image", tool = "image.generate", status, startedAt = start, updatedAt = at,
            displayHeader = new { summary = AssistantToolStepHeaders.Summary("image.generate", JsonSerializer.SerializeToElement(
                new { prompt = "Ein Käfer", name = "funkenkefer-front", width = 512, height = 512 }), default) },
            outputJson = progress is null ? null : JsonSerializer.Serialize(new { progress }),
        });
        Assert.True(list.Observe(session, "message", Image("running", start, null)));
        Assert.Equal("Bild erstellen: funkenkefer-front, 512 × 512", Assert.Single(list.Running(session)).Title);
        Assert.True(list.Observe(session, "message", Image("running", start.AddSeconds(1), "wartet, bis das vorige Bild fertig ist")));
        Assert.Equal("wartet, bis das vorige Bild fertig ist", Assert.Single(list.Running(session)).StatusText(start.AddSeconds(5)));
        Assert.True(list.Observe(session, "message", Image("running", start.AddSeconds(2), "Schritt 3 von 8")));
        Assert.Equal("läuft seit 0:30 · Schritt 3 von 8", Assert.Single(list.Running(session)).StatusText(start.AddSeconds(30)));
        Assert.True(list.Observe(session, "message", Image("cancelled", start.AddSeconds(40), null)));
        Assert.Empty(list.Running(session));
    }

    [Fact]
    public void AProcessIsShownOnceItHasRunForFiveSeconds()
    {
        var start = DateTimeOffset.UtcNow;
        var entry = new BackgroundProcessEntry(Guid.NewGuid(), "message", "step", ClientToolNames.CodingCommand, "git status", start, start.AddSeconds(3), null);
        Assert.Equal(TimeSpan.FromSeconds(4), entry.TimeUntilShown(start.AddSeconds(1)));
        Assert.Equal(TimeSpan.Zero, entry.TimeUntilShown(start.AddSeconds(5)));
        // Without a start time the last sign of life counts.
        Assert.Equal(TimeSpan.FromSeconds(5), (entry with { StartedAt = null }).TimeUntilShown(start.AddSeconds(3)));
    }

    [Fact]
    public void AStoppedImageIsNotAFailureAndTheEndOfTheRunDoesNotCompleteIt()
    {
        static string Status(object data) => MissumAiAssistantService.ServerToolStatus(JsonSerializer.SerializeToElement(data));
        Assert.Equal("completed", Status(new { success = true }));
        Assert.Equal("completed", Status(new { tool = "image.generate" }));
        Assert.Equal("cancelled", Status(new { success = false, errorCode = "image.stopped" }));
        Assert.Equal("failed", Status(new { success = false, errorCode = "image.timeout" }));
        var open = new Missum.Core.Models.AssistantToolStep("image", "image.generate", "running", null);
        Assert.Equal("interrupted", MissumAiAssistantService.CompleteOpenToolStep(open, "completed", null).Status);
        Assert.Equal("cancelled", MissumAiAssistantService.CompleteOpenToolStep(open, "cancelled", null).Status);
    }

    [Fact]
    public void SubagentProcessesFollowTheirOwnRunAndRunEndClearsOnlyItsOwner()
    {
        var session = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var list = new BackgroundProcessList();
        var childMessage = JsonSerializer.SerializeToElement(new
        {
            id = "child-message",
            toolSteps = new[]
            {
                Step("child-run", ClientToolNames.ResearchCodeExecute, "running", start, agentId: "agent-1"),
                Step("child-read", ClientToolNames.CodingRead, "running", start, agentId: "agent-1"),
            },
        });
        Assert.True(list.ObserveMessage(session, childMessage, "agent-1"));
        Assert.True(list.Observe(session, "parent", Step("parent-cmd", ClientToolNames.CodingCommand, "running", start)));
        var child = Assert.Single(list.Running(session), entry => entry.AgentId == "agent-1");
        Assert.Equal("child-message", child.MessageId);
        Assert.Single(list.Running(session, entry => entry.AgentId is null));
        Assert.True(list.EndRun(session, "agent-1"));
        Assert.Equal(ParentCommandOnly, list.Running(session).Select(entry => entry.StepId));
        Assert.True(list.EndRun(session));
        Assert.Empty(list.Running(session));
    }

    [Fact]
    public void StoredRunningStepOfAFinishedMessageIsNoProcess()
    {
        var session = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var list = new BackgroundProcessList();
        Assert.True(list.Observe(session, "old", Step("stale", ClientToolNames.CodingCommand, "running", start)));
        var finished = JsonSerializer.SerializeToElement(new
        {
            id = "old", status = "interrupted",
            toolSteps = new[] { Step("stale", ClientToolNames.CodingCommand, "running", start) },
        });
        Assert.True(list.ObserveMessage(session, finished));
        Assert.Empty(list.Running(session));
        var streaming = JsonSerializer.SerializeToElement(new
        {
            id = "new", status = "streaming",
            toolSteps = new[] { Step("live", ClientToolNames.SciencePublicationBuild, "running", start.AddMinutes(59)) },
        });
        Assert.True(list.ObserveMessage(session, streaming));
        Assert.Equal("Publikation erzeugen", Assert.Single(list.Running(session)).Title);
    }

    private static JsonElement Step(string id, string tool, string status, DateTimeOffset updatedAt, string? summary = null, string? agentId = null) =>
        JsonSerializer.SerializeToElement(new
        {
            id, tool, status, startedAt = updatedAt, updatedAt, agentId, detailsDeferred = true,
            displayHeader = new { version = 1, summary = summary ?? "" },
        });
}
