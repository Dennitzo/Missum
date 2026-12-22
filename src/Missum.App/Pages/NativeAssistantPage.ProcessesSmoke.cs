using System.Text.Json;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_PROCESSES=1: the right sidebar shows "Hintergrundprozesse" only while processes run; the tab
/// lists one row per running process; a row opens the process's tool tab with the readable command view; finished
/// processes disappear and the entry stays visible with 0. Writes processes-*.png and native-processes-validation.json.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private static readonly string[] SmokeBuildArguments = ["build", "Missum Labs.sln", "-c", "Release"];
    private static readonly string[] SmokeTestArguments = ["test", "tests/Missum.Tests"];

    private async Task VerifyProcessesSmokeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Hintergrundprozess-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?>();
        var chats = App.Current.GetService<IChatRepository>();
        var session = await chats.CreateSessionAsync("Hintergrundprozess-Smoke", _lifetime.Token);
        const string text = "Ich starte den Build und die Tests im Hintergrund.\n\n";
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, text, MessageStatus.Streaming, cancellationToken: _lifetime.Token);
        var started = DateTimeOffset.UtcNow.AddSeconds(-75);
        AssistantToolStep Step(string id, string tool, object input, string stdout, string status) => new(id, tool, status,
            InputJson: JsonSerializer.Serialize(input), OutputJson: JsonSerializer.Serialize(new { stdout, stderr = "", elapsedMilliseconds = 75_000, phase = "running", partial = true }),
            ContentOffset: text.Length, StartedAt: started, UpdatedAt: DateTimeOffset.UtcNow);
        var build = Step("smoke-build", "coding.command", new { executable = "dotnet", arguments = SmokeBuildArguments },
            "Wiederherstellung abgeschlossen.\nMissum.Core -> bin\\Release\\Missum.Core.dll\nBuild läuft …", "running");
        var tests = Step("smoke-tests", "coding.command", new { executable = "dotnet", arguments = SmokeTestArguments },
            "Testlauf gestartet.\n", "running");
        var read = new AssistantToolStep("smoke-read", "coding.read", "completed", InputJson: "{\"path\":\"README.md\"}", ContentOffset: text.Length,
            StartedAt: started, CompletedAt: started);
        AssistantToolStep[] steps = [build, tests, read];
        await chats.UpdateMessageWithToolStepsAsync(message.Id, text, MessageStatus.Streaming, steps, cancellationToken: _lifetime.Token);

        void Show(IReadOnlyList<AssistantToolStep> current)
        {
            var state = _snapshot.Clone().Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
            state["activeSessionId"] = JsonSerializer.SerializeToElement(session.Id);
            state["chatMode"] = JsonSerializer.SerializeToElement("coding");
            state["isRunning"] = JsonSerializer.SerializeToElement(true);
            state["isAiBusy"] = JsonSerializer.SerializeToElement(true);
            state["messages"] = JsonSerializer.SerializeToElement(new[]
            {
                new { id = message.Id, sessionId = session.Id, role = "assistant", content = text, status = "streaming",
                    createdAt = message.CreatedAt, updatedAt = DateTimeOffset.UtcNow, toolSteps = current },
            }, JsonOptions);
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(state));
            RenderMessagesNow(); UpdateLayout();
        }
        void Finish(AssistantToolStep step)
        {
            ApplyEvent("status.changed", JsonSerializer.SerializeToElement(new
            {
                sessionId = session.Id, messageId = message.Id,
                toolStep = new { id = step.Id, tool = step.Tool, status = "completed", startedAt = step.StartedAt, updatedAt = DateTimeOffset.UtcNow, completedAt = DateTimeOffset.UtcNow },
            }));
            UpdateLayout();
        }

        Show(steps);
        await Task.Delay(600);
        checks["entryVisible"] = BackgroundProcessesPanel.Visibility == Visibility.Visible;
        checks["countTwo"] = BackgroundProcessesSummaryCount.Text == "2";
        // Order in the inspector: Änderungen → Hintergrundprozesse → Quellen.
        var sections = InspectorSections.Children.ToList();
        checks["belowChanges"] = sections.IndexOf(BackgroundProcessesPanel) == sections.IndexOf(ChangesSummaryButton) + 1;
        report["sidebar"] = await CaptureWindowAsync("processes-1-sidebar.png");

        OpenProcessesTab();
        await Task.Delay(500);
        var rows = _processRows.Values.Select(row => row.Row).ToArray();
        checks["tabRows"] = rows.Length == 2 && _processesHost.Visibility == Visibility.Visible;
        checks["rowsWithoutIcons"] = rows.All(row => !Descendants(row).OfType<FontIcon>().Any());
        var stops = rows.Select(row => ((Grid)row.Parent).Children.OfType<Button>().Last()).ToArray();
        checks["stopPerRow"] = stops.Length == 2 && stops.All(stop => stop.IsEnabled && stop.Content is FontIcon { Glyph: "\uE71A" }
            && stop.ActualWidth == SendButton.ActualWidth);
        report["tab"] = await CaptureWindowAsync("processes-2-tab.png");
        // Nothing really runs here: the stop is refused with a notice and the button comes back.
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(stops[0])
            .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await Task.Delay(700);
        checks["refusedStopComesBack"] = stops[0].IsEnabled && _stoppingProcesses.Count == 0;

        OpenBackgroundProcess(_processRows.Values.First(row => row.Entry.StepId == build.Id).Entry);
        await WaitForAsync(() => _activeToolTab is { StepId: "smoke-build" }, "Der Prozess-Tab wurde nicht geöffnet");
        await Task.Delay(1500);
        var details = _activeToolTab!.Details;
        var shownText = string.Join("\n", Descendants(details).OfType<TextBlock>().Select(block => block.Text));
        var commandIndex = shownText.IndexOf("dotnet build", StringComparison.Ordinal);
        var outputIndex = shownText.IndexOf("Wiederherstellung abgeschlossen.", StringComparison.Ordinal);
        report["processTabText"] = shownText.Length > 1200 ? shownText[..1200] : shownText;
        checks["commandThenOutput"] = commandIndex >= 0 && outputIndex > commandIndex;
        checks["noJsonInProcessTab"] = !shownText.Contains("\"stdout\"", StringComparison.Ordinal) && !shownText.Contains("\"executable\"", StringComparison.Ordinal);
        report["processTab"] = await CaptureWindowAsync("processes-3-process.png");

        // A finished process leaves the list at once; with none left the sidebar entry hides.
        ShowChatView(); RenderSessionTabs();
        Finish(build);
        await Task.Delay(300);
        checks["finishedRemoved"] = BackgroundProcessesSummaryCount.Text == "1" && BackgroundProcessesPanel.Visibility == Visibility.Visible;
        Finish(tests);
        await Task.Delay(300);
        // The entry stays visible with 0; so does Quellen without sources.
        checks["zeroWhenEmpty"] = BackgroundProcessesPanel.Visibility == Visibility.Visible && BackgroundProcessesSummaryCount.Text == "0";
        checks["sourcesZero"] = SourcesPanel.Visibility == Visibility.Visible && SourcesSummaryCount.Text == "0";
        report["empty"] = await CaptureWindowAsync("processes-4-empty.png");

        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-processes-validation.json"),
            JsonSerializer.Serialize(report, SmokeJsonIndented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Hintergrundprozess-Smoke fehlgeschlagen: " + string.Join(", ", failed));
    }
}
