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
    /// Screens are announced like the Browser-Use smoke (browser-N.json, answered with .done).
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
            File.AppendAllText(Path.Combine(directory, "browser-progress.txt"), $"{DateTime.Now:HH:mm:ss} {text}{Environment.NewLine}");
        try
        {
            Progress("Warte auf die lokale AI.");
            var shell = App.Current.GetService<ShellViewModel>();
            await WaitForBrowserUseSmokeAsync(() => shell.IsAiServerReady, TimeSpan.FromMinutes(20), "Die lokale AI wurde nicht bereit.");
            // MISSUM_SMOKE_UI_COMPUTERUSE_TOOL=none sends a plain ChatGPT prompt (e.g. a cold model start check);
            // Computersteuerung belongs to Codex and runs in a scratch project there.
            // TOOL = menu entry name (default Computer-Use, e.g. "Browser-Use").
            var toolName = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_TOOL") is { Length: > 0 } named ? named : "Computer-Use";
            var withTool = toolName != "none";
            var mode = withTool && toolName != "Browser-Use" ? "coding" : "general";
            // A program integration is only listed once its mode is open: resolved when it is needed, not here.
            string ExpectedAction() => toolName switch
            {
                "Browser-Use" => BuiltInActionIds.BrowserUse,
                "Computer-Use" => BuiltInActionIds.ComputerUse,
                _ => Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_ACTION") is { Length: > 0 } actionId ? actionId
                    : S(Items(_snapshot, "actionDescriptors").FirstOrDefault(descriptor => S(descriptor, "displayName") == toolName), "actionId"),
            };
            if (mode == "coding")
            {
                var project = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_WORKSPACE") is { Length: > 0 } existing
                    ? Path.GetFullPath(existing) : Path.Combine(directory, "project");
                Directory.CreateDirectory(project);
                report["workspace"] = project;
                await NavigateAsync("session.projectCreate", new { workspacePath = project, chatMode = mode });
            }
            else if (_mode != mode) await NavigateAsync("mode.switch", new { chatMode = mode });
            await WaitForBrowserUseSmokeAsync(() => _mode == mode, TimeSpan.FromSeconds(30), "Der Modus " + mode + " wurde nicht geöffnet.");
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
                    await CaptureBrowserUseSmokeAsync(directory, ++step, "tools-menu");
                    if (new ButtonAutomationPeer(entry).GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
                    await WaitForBrowserUseSmokeAsync(() => !_composerToolSelectionBusy && selected(), TimeSpan.FromSeconds(20), name + " wurde nicht aktiviert.");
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
                await WaitForBrowserUseSmokeAsync(() => _running, TimeSpan.FromSeconds(60), "Der AI-Lauf startete nicht.");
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
            await CaptureBrowserUseSmokeAsync(directory, ++step, "desktop-result");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            report["error"] = exception.ToString();
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "browser-report.json"), JsonSerializer.Serialize(report, ComputerScenarioReportOptions));
            DispatcherQueue.TryEnqueue(() => App.Current.MainWindow?.Close());
        }
    }

    // MISSUM_SMOKE_UI_COMPUTERUSE_ALLSTEPS=1 records every tool step, not only those of the tool under test.
    private IEnumerable<JsonElement> ComputerScenarioSteps() => _messages.Values
        .SelectMany(MessageSteps)
        .Where(item => S(item, "tool") is var tool && (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE_ALLSTEPS") == "1"
            || tool is "computer.observe" or "computer.act" or "browser.use"
            or "memory.sessions.search" or "image.input" or "media.analyze"
            || tool.StartsWith("unreal.", StringComparison.Ordinal) || tool.StartsWith("blender.", StringComparison.Ordinal)));

    private static string Cut(string value) => value.Length <= 4000 ? value : value[..4000] + "…";
}
