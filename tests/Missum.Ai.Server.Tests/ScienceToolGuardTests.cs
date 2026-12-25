using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Tests;

/// <summary>
/// Older Science task texts still ask for source excerpt files, the project PDF script, lake and wait commands.
/// These calls are answered with receipts that name the Missum tool replacing them.
/// </summary>
public sealed class ScienceToolGuardTests
{
    private static JsonElement J(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private static JsonElement Command(string executable, params string[] arguments) =>
        JsonSerializer.SerializeToElement(new { executable, arguments, workingDirectory = "." });

    [Theory]
    [InlineData(ClientToolNames.CodingWrite, "inputs/gowdy_Gowdy1971_excerpts.txt")]
    [InlineData(ClientToolNames.CodingWrite, "Inputs\\verallg_source_shtanov.txt")]
    [InlineData(ClientToolNames.CodingEdit, "inputs/gowdy_Gowdy1974_excerpts.txt")]
    public void SourceFilesAreRedirectedToCitationsInTheLiteratureChapter(string tool, string path)
    {
        var exception = Assert.Throws<ArgumentException>(() => ScienceProjectLayout.Validate(tool,
            JsonSerializer.SerializeToElement(new { path, content = "Bibliographie: R. H. Gowdy …" })));
        Assert.Contains("nicht als Dateien gespeichert", exception.Message, StringComparison.Ordinal);
        Assert.Contains("### Fachliteratur", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Zitierschlüssel", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePublicationScriptIsReplacedByTheBuildTool()
    {
        var exception = Assert.Throws<ArgumentException>(() => ScienceProjectLayout.Validate(ClientToolNames.CodingCommand,
            Command("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ".\\Publikation-erzeugen.ps1")));
        Assert.Contains("science.buildPublication", exception.Message, StringComparison.Ordinal);
        // Without the build tool the command stays the only way.
        ScienceProjectLayout.Validate(ClientToolNames.CodingCommand,
            Command("powershell.exe", "-File", ".\\Publikation-erzeugen.ps1"), publicationToolAvailable: false);
    }

    [Theory]
    [InlineData("lake", "env", "lean", "work/lean/GowdyAlgebra.lean")]
    [InlineData("C:\\Users\\AMD\\.elan\\bin\\lake.exe", "build")]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "cd work/lean; lake env lean GowdyAlgebra.lean")]
    [InlineData("lean", "work/lean/GowdyAlgebra.lean")]
    public void LeanCommandsAreReplacedByTheFormalProofTool(string executable, params string[] arguments)
    {
        var exception = Assert.Throws<ArgumentException>(() => ScienceProjectLayout.Validate(ClientToolNames.CodingCommand,
            Command(executable, arguments)));
        Assert.Contains("math.formalProof", exception.Message, StringComparison.Ordinal);
        Assert.Contains("operation=check", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OrdinaryScriptsAndLeanFileReadsStayPossible()
    {
        ScienceProjectLayout.Validate(ClientToolNames.CodingCommand, Command(".venv/Scripts/python.exe", "work/phase21_gowdy_reduktion.py"));
        ScienceProjectLayout.Validate(ClientToolNames.CodingCommand, Command("python", "work/lean.py"));
        ScienceProjectLayout.Validate(ClientToolNames.CodingCommand,
            Command("powershell.exe", "-NoProfile", "-Command", "Get-Content work/lean/GowdyAlgebra.lean | Select-Object -First 5"));
        ScienceProjectLayout.Validate(ClientToolNames.CodingCommand, Command("lake", "build"), leanToolAvailable: false);
        ScienceProjectLayout.Validate(ClientToolNames.CodingRead, J("""{"path":"inputs/verallg_source_shtanov.txt"}"""));
    }

    [Theory]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "Write-Host 'waiting'")]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "Start-Sleep -Seconds 10; Write-Host 'waiting for build'")]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "Get-Date; Write-Host 'build still running'")]
    [InlineData("powershell", "-NoProfile", "Write-Output 'warte'")]
    [InlineData("cmd.exe", "/d", "/c", "echo waiting & timeout /t 5")]
    [InlineData("timeout", "/t", "30")]
    [InlineData("python.exe", "-c", "print('test')")]
    [InlineData("python.exe", "-c", "print('calling science build via tool')")]
    [InlineData("python", "-c", "import time; time.sleep(1); print('done')")]
    [InlineData(".venv/Scripts/python.exe", "-u", "-c", "print(\"ready\")")]
    [InlineData("node", "-e", "console.log('waiting')")]
    public void WaitAndEchoCommandsAreIdle(string executable, params string[] arguments) =>
        Assert.True(CodingCommandGuard.IsIdleCommand(Command(executable, arguments)));

    [Theory]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "Start-Sleep -Seconds 30; Get-Item .\\publication-build.json")]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "Get-Content .\\publication-build.json | Select-String status")]
    [InlineData("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ".\\wait.ps1")]
    [InlineData("powershell.exe", "-NoProfile", "-Command", "Write-Output 'x' > notes.txt")]
    [InlineData(".venv/Scripts/python.exe", "work/check.py")]
    [InlineData("dotnet", "test")]
    [InlineData("python.exe", "-c", "import pathlib; print(pathlib.Path('Publikation.md').stat().st_size)")]
    [InlineData("python.exe", "-c", "import numpy; print('ok')")]
    [InlineData("python.exe", "-c", "print(f'{1+1}')")]
    [InlineData("python.exe", "-V")]
    [InlineData("python.exe", "work/print_test.py", "-c", "print('x')")]
    public void CommandsThatDoRealWorkAreNotIdle(string executable, params string[] arguments) =>
        Assert.False(CodingCommandGuard.IsIdleCommand(Command(executable, arguments)));

    [Fact]
    public void IdleCommandsAreAlwaysRefusedAndPointToTheMeantTool()
    {
        // De-Broglie-Bohm (Muse Spark): stuck before coding.updatePlan, the model ran print('test') for hours.
        var idle = Command("python.exe", "-c", "print('test')");
        var placeholder = Assert.Throws<ArgumentException>(() =>
            CodingCommandGuard.ThrowIfIdle(ClientToolNames.CodingCommand, idle, backgroundRunning: false));
        Assert.Contains("coding.updatePlan", placeholder.Message, StringComparison.Ordinal);
        Assert.Contains("science.buildPublication", placeholder.Message, StringComparison.Ordinal);
        var waiting = Assert.Throws<ArgumentException>(() =>
            CodingCommandGuard.ThrowIfIdle(ClientToolNames.CodingCommand, idle, backgroundRunning: true));
        Assert.Contains("process.wait", waiting.Message, StringComparison.Ordinal);
        CodingCommandGuard.ThrowIfIdle(ClientToolNames.CodingCommand, Command("python.exe", "work/check.py"), backgroundRunning: false);
    }

    [Fact]
    public void TheCompletionOfAStageWaitsForAnUncheckedLeanFile()
    {
        const string file = "work/lean/GowdyAlgebra.lean";
        var held = CompleteAfter(Write("w1", file));
        var note = AssertHeld(held);
        Assert.Contains(file, note, StringComparison.Ordinal);
        Assert.Contains("math.formalProof", note, StringComparison.Ordinal);
        // The outcome is stored, and the first plan call after the check completes the stage without repeating anything.
        Assert.Equal("clarified", Assert.Single(held.State.Science!.Stages).Outcome);
        var state = held.State;
        foreach (var (call, result) in new[] { Check("p1", file, true), CounterCheck("c1", file, valid: true) })
            state = CodingWorkingStateReducer.ObserveToolResult(state, call, result);
        var finished = CodingWorkingStateReducer.UpdatePlan(state, J("""{"nextStep":"Bericht schreiben"}"""), runningLeanChecks: []);
        Assert.Equal("completed", Assert.Single(finished.State.Plan).Status);
        Assert.Contains("Jetzt abgeschlossen: p2.", finished.Notes);

        // While its check still runs in the background, the note asks to wait instead of restarting it.
        Assert.Contains("process.wait", AssertHeld(CompleteAfter("lean", [file], Write("w1", file))), StringComparison.Ordinal);
        // A run without the Lean tool cannot check anything.
        Assert.Equal("completed", Assert.Single(CompleteAfter("lean", null, Write("w1", file)).State.Plan).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACheckAfterTheLastChangeReleasesTheStage(bool kernelAccepted) =>
        AssertCompleted(CompleteAfter(Write("w1", "work/lean/GowdyAlgebra.lean"),
            Check("p1", "work/lean/GowdyAlgebra.lean", kernelAccepted), CounterCheck("c1", "work/lean/GowdyAlgebra.lean", valid: true)));

    [Fact]
    public void EveryChangedLeanFileNeedsAValidCounterCheck()
    {
        const string file = "work/lean/GowdyAlgebra.lean";
        Assert.Contains("operation=counterCheck", AssertHeld(CompleteAfter(Write("w1", file), Check("p1", file, true))), StringComparison.Ordinal);

        // A valid counter check after the last change releases it, also with a surviving variant (a reported finding).
        AssertCompleted(CompleteAfter(Write("w1", file), Check("p1", file, true), CounterCheck("c1", file, valid: true)));
        // An invalid one (ORIGINAL fails or unknown theorem name) counts as none; a later change needs a new one.
        AssertHeld(CompleteAfter(Write("w1", file), Check("p1", file, true), CounterCheck("c1", file, valid: false)));
        AssertHeld(CompleteAfter(Write("w1", file), Check("p1", file, true), CounterCheck("c1", file, valid: true),
            Write("w2", file), Check("p2", file, true)));
    }

    [Fact]
    public void AnAcceptedCheckBringsItsCounterChecksAndAnUnprovedFileGetsTheWayOut()
    {
        const string file = "work/lean/GowdyAlgebra.lean";
        // The accepted check carries its counter checks; findings are hints and never keep the stage open.
        var probed = (new LmToolCall("p1", ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { projectId = "research-x", operation = "check", path = file })),
            JsonSerializer.Serialize(new { status = "completed", result = new { success = true, formalVerification = "KernelAccepted", lean = new { formalVerification = "KernelAccepted",
                axiomAudit = "passed", source = "lean/GowdyAlgebra.lean", gegenproben = new { anzahlBefunde = 1, fazit = "1 Befund(e)." } } } }));
        AssertCompleted(CompleteAfter(Write("w1", file), probed));
        // A later change needs a new check.
        AssertHeld(CompleteAfter(Write("w1", file), probed, Write("w2", file)));

        // The last check failed: a counter check would have to fail, too. The note names the way out.
        var unproved = AssertHeld(CompleteAfter(Write("w1", file), Check("p1", file, false)));
        Assert.Contains("ist nicht bewiesen", unproved, StringComparison.Ordinal);
        Assert.Contains("nimm den offenen Satz aus der Datei", unproved, StringComparison.Ordinal);
        Assert.DoesNotContain("counterCheck", unproved, StringComparison.Ordinal);
    }

    [Fact]
    public void ATheoremNameErrorInThePublicationKeepsThePublicationStageOpen()
    {
        static (LmToolCall, string) Publication(string id, int errors) =>
            (new(id, ClientToolNames.CodingWrite, JsonSerializer.SerializeToElement(new { path = "Publikation.md", content = "Text" })),
                JsonSerializer.Serialize(new { success = true, path = "Publikation.md", publikationsabgleich = new { fehler = errors, warnungen = 0, hinweise = 0 } }));
        Assert.Contains("Regel P1", AssertHeld(CompleteAfter("publication", [], Publication("w1", 1))), StringComparison.Ordinal);
        // Corrected publication: the stage completes; a stage without a publication check is never affected.
        AssertCompleted(CompleteAfter("publication", [], Publication("w1", 1), Publication("w2", 0)));
        AssertCompleted(CompleteAfter("numeric", [], Publication("w1", 1)));
    }

    [Fact]
    public void AChangeAfterTheCheckNeedsANewCheckButOnlyForACompletion()
    {
        const string file = "work/lean/GowdyAlgebra.lean";
        var held = CompleteAfter(Write("w1", file), Check("p1", file, true), Write("w2", file));
        AssertHeld(held);
        // A stage that stays open is not affected.
        var open = CodingWorkingStateReducer.UpdatePlan(held.State, J("""{"steps":[{"id":"p2","status":"in_progress"}]}"""), runningLeanChecks: []);
        Assert.False(Assert.Single(open.State.Science!.Stages).CompletionPending);
        Assert.Empty(open.Notes);
    }

    private static readonly string[] Theorems = ["t"];

    [Fact]
    public void ACounterCheckOrAHonestyFindingIsNotACheckOfTheFile()
    {
        // Skill „Lean-Beweis“: counter checks are drafts, and a FEHLER of lean_ehrlichkeit.py withholds the check.
        var counterCheck = (new LmToolCall("c1", ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new
            { projectId = "research-x", operation = "counterCheck", path = "work/lean/GowdyAlgebra.lean", theorems = Theorems })),
            JsonSerializer.Serialize(new { success = true, operation = "counterCheck", counterCheck = true, survivors = 0 }));
        var blocked = (new LmToolCall("p1", ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new
            { projectId = "research-x", operation = "check", path = "work/lean/GowdyAlgebra.lean" })),
            JsonSerializer.Serialize(new { success = false, honestyBlocked = true, formalVerification = "NotEstablished" }));
        foreach (var step in new[] { counterCheck, blocked })
            Assert.Contains("lean_ehrlichkeit.py", AssertHeld(CompleteAfter(Write("w1", "work/lean/GowdyAlgebra.lean"), step)), StringComparison.Ordinal);
    }

    private static void AssertCompleted(CodingPlanUpdate update)
    {
        Assert.Equal("completed", Assert.Single(update.State.Plan).Status);
        Assert.Empty(update.Notes);
    }

    private static string AssertHeld(CodingPlanUpdate update)
    {
        Assert.Equal("in_progress", Assert.Single(update.State.Plan).Status);
        Assert.True(Assert.Single(update.State.Science!.Stages).CompletionPending);
        return Assert.Single(update.Notes);
    }

    private static (LmToolCall Call, string Result) Write(string id, string path) =>
        (new(id, ClientToolNames.CodingWrite, JsonSerializer.SerializeToElement(new { path, content = "theorem t : True := trivial" })),
            JsonSerializer.Serialize(new { success = true, path }));

    private static (LmToolCall Call, string Result) Check(string id, string path, bool accepted) =>
        (new(id, ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { projectId = "research-x", operation = "check", path })),
            JsonSerializer.Serialize(new { success = accepted, formalVerification = accepted ? "KernelAccepted" : "CompilerRejected",
                axiomAudit = accepted ? "passed" : "notRun", exitCode = accepted ? 0 : 1 }));

    private static (LmToolCall Call, string Result) CounterCheck(string id, string path, bool valid) =>
        (new(id, ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { projectId = "research-x", operation = "counterCheck", path, theorems = Theorems })),
            JsonSerializer.Serialize(new { success = valid, operation = "counterCheck", counterCheck = true, survivors = valid ? 1 : 0 }));

    private static CodingPlanUpdate CompleteAfter(params (LmToolCall Call, string Result)[] steps) => CompleteAfter("lean", [], steps);

    private static CodingPlanUpdate CompleteAfter(string checkKind, string[]? runningLeanChecks, params (LmToolCall Call, string Result)[] steps)
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(
            CodingWorkingState.Create("Gowdy-Reduktion") with { Science = new(ScienceSkill.Profile, []) },
            J("""{"steps":[{"id":"p2","title":"Phase 2: Gowdy-Reduktion","status":"in_progress"}],"scienceStages":[{"id":"p2","question":"Ist die Algebra erster Klasse?","strategy":"Symbolische Rechnung und Lean-Kern","checks":[{"id":"check","kind":"KIND","required":true}]}]}""".Replace("KIND", checkKind, StringComparison.Ordinal)));
        foreach (var (call, result) in steps) state = CodingWorkingStateReducer.ObserveToolResult(state, call, result);
        return CodingWorkingStateReducer.UpdatePlan(state,
            J("""{"steps":[{"id":"p2","title":"Phase 2: Gowdy-Reduktion","status":"completed"}],"scienceStages":[{"id":"p2","outcome":"clarified"}]}"""),
            runningLeanChecks: runningLeanChecks);
    }
}
