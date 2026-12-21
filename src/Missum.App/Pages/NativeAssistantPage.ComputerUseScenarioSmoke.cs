using System.Diagnostics;
using System.Text.Json;
using Missum.App.ViewModels;
using Missum.Core.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private static readonly JsonSerializerOptions ComputerScenarioReportOptions = new() { WriteIndented = true };

    /// <summary>
    /// Real Computer-Use scenario (MISSUM_SMOKE_UI_COMPUTERUSE=&lt;dir&gt;, prompt in
    /// MISSUM_SMOKE_UI_COMPUTERUSE_PROMPT): selects Computersteuerung in ChatGPT mode through the
    /// real "+" menu, sends the task and records every computer.* step and the final answer.
    /// Each screen is announced as screen-N.json (window rectangle) and answered with screen-N.done.
    /// MISSUM_SMOKE_UI_COMPUTERUSE_TOOL may also name a program integration of the menu (for example
    /// "Unreal Engine"); its tool steps, image.input and media.analyze are recorded as well.
    /// MISSUM_SMOKE_UI_COMPUTERUSE_MINUTES raises the run limit (a cold large model plus an editor start).
    /// MISSUM_SMOKE_UI_COMPUTERUSE_WORKSPACE opens an existing project folder instead of a scratch project
    /// (an Unreal project with its assets, for example). MISSUM_SMOKE_UI_COMPUTERUSE_FOLLOWUPS=1 keeps the
    /// session open after each run: the report of run N is turn-N.json, the next prompt is read from
    /// prompt-(N+1).txt in the same folder, and a file named "end" closes the app.
    /// </summary>
    private async Task VerifyComputerUseScenarioSmokeAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var report = new Dictionary<string, object?>();
        var step = 0;
        var window = App.Current.MainWindow ?? throw new InvalidOperationException("Hauptfenster fehlt.");
        window.AppWindow.Move(new Windows.Graphics.PointInt32(40, 40));
        window.AppWindow.Resize(SmokeWindowSize(1100, 760));
        void Progress(string text) =>
            File.AppendAllText(Path.Combine(directory, "scenario-progress.txt"), $"{DateTime.Now:HH:mm:ss} {text}{Environment.NewLine}");
        try
        {
            Progress("Warte auf die lokale AI.");
            var shell = App.Current.GetService<ShellViewModel>();
            await WaitForScenarioAsync(() => shell.IsAiServerReady, TimeSpan.FromMinutes(20), "Die lokale AI wurde nicht bereit.");
            // MISSUM_SMOKE_UI_COMPUTERUSE_TOOL=none sends the prompt without a selected tool: Computer-Use is still part of
            // the run and works on web pages in the Missum browser (the desktop stays locked).
            // TOOL = menu entry name (default Computer-Use).
            var toolName = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_TOOL") is { Length: > 0 } named ? named : "Computer-Use";
            var withTool = toolName != "none";
            // MISSUM_SMOKE_UI_COMPUTERUSE_MODE=general runs Computer-Use in ChatGPT mode (no project folder).
            var mode = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_MODE") is "general" or "coding" or "claudescience"
                ? Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_MODE")!
                : withTool ? "coding" : "general";
            // A program integration is only listed once its mode is open: resolved when it is needed, not here.
            string ExpectedAction() => toolName switch
            {
                "Computer-Use" => BuiltInActionIds.ComputerUse,
                _ => Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_ACTION") is { Length: > 0 } actionId ? actionId
                    : S(Items(_snapshot, "actionDescriptors").FirstOrDefault(descriptor => S(descriptor, "displayName") == toolName), "actionId"),
            };
            if (mode is "coding" or "claudescience")
            {
                var project = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_WORKSPACE") is { Length: > 0 } existing
                    ? Path.GetFullPath(existing) : Path.Combine(directory, "project");
                Directory.CreateDirectory(project);
                report["workspace"] = project;
                await NavigateAsync("session.projectCreate", new { workspacePath = project, chatMode = mode });
            }
            else if (_mode != mode) await NavigateAsync("mode.switch", new { chatMode = mode });
            await WaitForScenarioAsync(() => _mode == mode, TimeSpan.FromSeconds(30), "Der Modus " + mode + " wurde nicht geöffnet.");
            async Task SelectToolAsync(string name, Func<bool> selected)
            {
                Progress("Wähle " + name + " im Werkzeugmenü.");
                var menu = ShowComposerTools();
                try
                {
                    await Task.Delay(600, _lifetime.Token);
                    var rows = (StackPanel)((ScrollViewer)menu.Content).Content;
                    Button? entry = null;
                    foreach (var row in rows.Children)
                        if (row is Button button && AutomationProperties.GetName(button) == name) entry = button;
                    report["menuEnabled:" + name] = entry?.IsEnabled;
                    report["disabledReason:" + name] = S(Items(_snapshot, "actionDescriptors")
                        .FirstOrDefault(descriptor => S(descriptor, "displayName") == name), "disabledReason");
                    if (entry is not { IsEnabled: true })
                        throw new InvalidOperationException(name + " fehlt im Werkzeugmenü oder ist gesperrt.");
                    await CaptureScenarioScreenAsync(directory, ++step, "tools-menu");
                    if (new ButtonAutomationPeer(entry).GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
                    await WaitForScenarioAsync(() => !_composerToolSelectionBusy && selected(), TimeSpan.FromSeconds(20), name + " wurde nicht aktiviert.");
                }
                finally { menu.Hide(); }
            }
            if (withTool)
            {
                await SelectToolAsync(toolName, () => SelectedToolChip.Visibility == Visibility.Visible
                    && ExpectedAction() is { Length: > 0 } expected && _selectedAction == expected);
                report["expectedAction"] = ExpectedAction();
                report["chip"] = AutomationProperties.GetName(SelectedToolChip);
            }

            var prompt = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_PROMPT") is { Length: > 0 } custom ? custom
                : "Öffne den Windows-Rechner und berechne 12 mal 7. Nenne mir das Ergebnis, das der Rechner anzeigt.";
            report["prompt"] = prompt;
            var followUps = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_FOLLOWUPS") == "1";
            var limit = TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_MINUTES"),
                out var minutes) && minutes is > 0 and <= 600 ? minutes : 30);
            var watch = Stopwatch.StartNew();
            var turn = 0;
            for (string? next = prompt; next is not null;)
            {
                turn++;
                Composer.Text = next;
                Progress($"Sende Prompt {turn}.");
                if (new ButtonAutomationPeer(SendButton).GetPattern(PatternInterface.Invoke) is IInvokeProvider send) send.Invoke();
                await WaitForScenarioAsync(() => _running, TimeSpan.FromSeconds(60), "Der AI-Lauf startete nicht.");
                var lastCount = 0;
                var lastStepState = "";
                while (_running && watch.Elapsed < limit)
                {
                    var current = ComputerScenarioSteps().ToArray();
                    var count = current.Length;
                    var lastState = count == 0 ? "" : S(current[^1], "tool") + " " + S(current[^1], "status");
                    if (count != lastCount || lastState != lastStepState)
                    {
                        Progress($"{count} Werkzeugschritte, zuletzt {lastState}.");
                        lastCount = count;
                        lastStepState = lastState;
                    }
                    await Task.Delay(1000, _lifetime.Token);
                }
                if (!followUps) break;
                // One report per run, written as soon as it ends, so the tester can read it before the next prompt.
                await File.WriteAllTextAsync(Path.Combine(directory, $"turn-{turn}.json"), JsonSerializer.Serialize(new
                {
                    turn,
                    prompt = next,
                    runFinished = !_running,
                    answer = _messages.Values.Where(message => S(message, "role") == "assistant").Select(message => S(message, "content")).LastOrDefault(),
                    errorBar = ErrorBar.IsOpen ? $"{ErrorBar.Title} {ErrorBar.Message}".Trim() : null,
                    steps = ComputerScenarioSteps().Select(item => new { tool = S(item, "tool"), status = S(item, "status"), detail = Cut(S(item, "detail")) }),
                }, ComputerScenarioReportOptions));
                Progress($"Lauf {turn} beendet. Warte auf prompt-{turn + 1}.txt oder end.");
                next = null;
                var following = Path.Combine(directory, $"prompt-{turn + 1}.txt");
                while (watch.Elapsed < limit && !File.Exists(Path.Combine(directory, "end")))
                {
                    if (File.Exists(following))
                    {
                        await Task.Delay(300, _lifetime.Token); // the writer may still hold the file
                        next = (await File.ReadAllTextAsync(following, _lifetime.Token)).Trim();
                        if (next.Length == 0) next = null;
                        break;
                    }
                    await Task.Delay(500, _lifetime.Token);
                }
            }
            report["turns"] = turn;
            report["runFinished"] = !_running;
            report["elapsedSeconds"] = (int)watch.Elapsed.TotalSeconds;
            report["agents"] = await AgentTabSmokeReportAsync();
            var steps = ComputerScenarioSteps().ToArray();
            report["computerSteps"] = steps.Select(item => new
            {
                tool = S(item, "tool"),
                status = S(item, "status"),
                detail = Cut(S(item, "detail")),
                input = Cut(S(item, "inputJson")),
                output = Cut(S(item, "outputJson")),
                started = S(item, "startedAt"),
                completed = S(item, "completedAt"),
            }).ToArray();
            await File.WriteAllTextAsync(Path.Combine(directory, "tool-steps.json"), JsonSerializer.Serialize(steps.Select(item => new
            {
                tool = S(item, "tool"),
                status = S(item, "status"),
                detail = S(item, "detail"),
                input = S(item, "inputJson"),
                output = S(item, "outputJson"),
            }), ComputerScenarioReportOptions));
            report["answer"] = _messages.Values.Where(message => S(message, "role") == "assistant").Select(message => S(message, "content")).LastOrDefault();
            report["errorBar"] = ErrorBar.IsOpen ? $"{ErrorBar.Title} {ErrorBar.Message}".Trim() : null;
            await CaptureScenarioScreenAsync(directory, ++step, "desktop-result");
            // The agent tab with its tool rows (each Computer-Use row names its step).
            if (_subagents.Values.FirstOrDefault(child => child.SessionId == _session) is { } agent)
            {
                await ActivateSubagentTabAsync(agent);
                await Task.Delay(1500, _lifetime.Token);
                await CaptureScenarioScreenAsync(directory, ++step, "agent-tab");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            report["error"] = exception.ToString();
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "scenario-report.json"), JsonSerializer.Serialize(report, ComputerScenarioReportOptions));
            DispatcherQueue.TryEnqueue(() => App.Current.MainWindow?.Close());
        }
    }

    // MISSUM_SMOKE_UI_COMPUTERUSE_ALLSTEPS=1 records every tool step, not only those of the tool under test.
    // Inline agents (Computer-Use) act in their own tab: their steps count as the run's steps.
    private IEnumerable<JsonElement> ComputerScenarioSteps() => _messages.Values
        .Concat(_subagents.Values.Where(child => child.SessionId == _session).SelectMany(child => child.Messages.Values))
        .SelectMany(MessageSteps).DistinctBy(item => S(item, "id"))
        .Where(item => S(item, "tool") is var tool && (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_ALLSTEPS") == "1"
            || tool is "computer.observe" or "computer.act"
            or "memory.sessions.search" or "image.input" or "media.analyze"
            || tool.StartsWith("unreal.", StringComparison.Ordinal) || tool.StartsWith("blender.", StringComparison.Ordinal)));

    /// <summary>The agent tabs of this session: title, kind, state and the main agent's task as their first prompt.</summary>
    private async Task<object[]> AgentTabSmokeReportAsync()
    {
        var children = _subagents.Values.Where(child => child.SessionId == _session).ToArray();
        foreach (var child in children) _ = await EnsureSubagentTranscriptAsync(child);
        return children.Select(child =>
        {
            var ordered = child.Messages.Values.OrderBy(message => S(message, "createdAt"), StringComparer.Ordinal).ToArray();
            return (object)new
            {
                agentId = child.AgentId, title = child.Title, kind = S(child.Snapshot, "kind"), status = child.Status, tabOpen = child.TabOpen,
                firstRole = ordered.Select(message => S(message, "role")).FirstOrDefault(),
                firstPrompt = Cut(ordered.Where(message => S(message, "role") == "user").Select(message => S(message, "content")).FirstOrDefault() ?? ""),
                steps = ordered.SelectMany(MessageSteps).Count(),
                rows = ordered.SelectMany(MessageSteps).Where(item => S(item, "tool").StartsWith("computer.", StringComparison.Ordinal))
                    .Select(item => S(item, "tool") + " · " + RowSummary(item)).ToArray(),
                answer = Cut(ordered.Where(message => S(message, "role") == "assistant").Select(message => S(message, "content")).LastOrDefault() ?? ""),
            };
        }).ToArray();
    }

    /// <summary>The header summary a tool row shows (its saved display header, or one made from its input and result).</summary>
    private static string RowSummary(JsonElement item) =>
        item.TryGetProperty("displayHeader", out var header) && header.ValueKind == JsonValueKind.Object
            && header.TryGetProperty("summary", out var summary) && summary.GetString() is { Length: > 0 } saved
            ? saved
            : ToolStepView.ToolSummary(S(item, "tool"), ToolStepView.ReadMetadata(S(item, "inputJson")),
                ToolStepView.ReadMetadata(S(item, "outputJson")));

    private static string Cut(string value) => value.Length <= 4000 ? value : value[..4000] + "…";

    private async Task WaitForScenarioAsync(Func<bool> condition, TimeSpan timeout, string failure)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout) throw new TimeoutException(failure);
            await Task.Delay(250, _lifetime.Token);
        }
    }

    /// <summary>Announces the window area as screen-N.json and waits until the harness saved it (screen-N.done).</summary>
    private async Task CaptureScenarioScreenAsync(string directory, int step, string name)
    {
        var window = App.Current.MainWindow!;
        await Task.Delay(500, _lifetime.Token);
        var position = window.AppWindow.Position;
        var size = window.AppWindow.Size;
        await File.WriteAllTextAsync(Path.Combine(directory, $"screen-{step}.json"), JsonSerializer.Serialize(new
        {
            step, name, x = position.X, y = position.Y, width = size.Width, height = size.Height,
        }), _lifetime.Token);
        var done = Path.Combine(directory, $"screen-{step}.done");
        var watch = Stopwatch.StartNew();
        while (!File.Exists(done))
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException($"Keine Bildschirmaufnahme für {name} erhalten.");
            await Task.Delay(100, _lifetime.Token);
        }
    }
}
