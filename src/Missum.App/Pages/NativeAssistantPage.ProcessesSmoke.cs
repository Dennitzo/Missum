using System.Text.Json;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_PROCESSES=1: the right sidebar shows "Hintergrundprozesse" below "Quellen" with one indented,
/// single-line row per running process; the stop button appears under the pointer; a row opens the process's tool
/// tab with the readable command view; finished processes disappear and the entry stays visible with 0. Writes processes-*.png and native-processes-validation.json.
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
        // An image has no local process: the gateway draws it and reports how far it is.
        var image = new AssistantToolStep("smoke-image", "image.generate", "running",
            InputJson: "{\"prompt\":\"Ein Funkenkäfer von vorn\",\"name\":\"funkenkefer-front\",\"width\":512,\"height\":512}",
            OutputJson: "{\"progress\":\"Schritt 3 von 8\"}", ContentOffset: text.Length, StartedAt: started, UpdatedAt: DateTimeOffset.UtcNow);
        AssistantToolStep[] steps = [build, tests, image, read];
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
        checks["countThree"] = BackgroundProcessesSummaryCount.Text == "3";
        // Order in the inspector: Änderungen → Quellen → Hintergrundprozesse.
        var sections = InspectorSections.Children.ToList();
        checks["belowSources"] = sections.IndexOf(BackgroundProcessesPanel) == sections.IndexOf(SourcesPanel) + 1
            && sections.IndexOf(SourcesPanel) == sections.IndexOf(ChangesSummaryButton) + 1;
        report["sidebar"] = await CaptureWindowAsync("processes-1-sidebar.png");

        var rows = steps.Take(3).Select(step => _processRows[step.Id]).ToArray();
        checks["rowPerProcess"] = _processRows.Count == 3 && BackgroundProcessesList.Children.Count == 3;
        checks["names"] = rows[0].Title.Text == "dotnet build \"Missum Labs.sln\" -c Release"
            && rows[2].Title.Text.EndsWith(": funkenkefer-front, 512 × 512", StringComparison.Ordinal);
        checks["planTypography"] = rows.All(row => row.Title is { FontSize: 13, LineHeight: 19, TextWrapping: TextWrapping.NoWrap, TextTrimming: TextTrimming.CharacterEllipsis });
        checks["oneLine"] = rows.All(row => row.Root.ActualHeight is > 0 and < 32 && row.Title.ActualHeight < 25);
        checks["cutOff"] = rows[0].Title.IsTextTrimmed;
        checks["indented"] = rows[0].Title.TransformToVisual(BackgroundProcessesPanel).TransformPoint(default).X >= 26;
        checks["imageProgress"] = ProcessStatusText(rows[2].Entry, DateTimeOffset.UtcNow).Contains(NativeText.IsEnglish ? "Step 3 of 8" : "Schritt 3 von 8", StringComparison.Ordinal);
        checks["stopHidden"] = rows.All(row => row.Stop.Visibility == Visibility.Collapsed);
        // The keyboard shows the stop button exactly like the pointer does.
        rows[0].Open.Focus(FocusState.Keyboard);
        await Task.Delay(200);
        checks["stopOnFocus"] = rows[0].Stop.Visibility == Visibility.Visible && rows[1].Stop.Visibility == Visibility.Collapsed;
        double Right(FrameworkElement element) => element.TransformToVisual(BackgroundProcessesPanel).TransformPoint(default).X + element.ActualWidth;
        checks["stopInCountColumn"] = rows[0].Stop.Content is Border square
            && Math.Abs(Right(square) - Right(BackgroundProcessesSummaryCount)) < 1;
        checks["stopSquare"] = rows[0].Stop is { BorderThickness.Left: 0, Content: Border { ActualWidth: 11, ActualHeight: 11, BorderThickness.Left: 0 } fill }
            && ReferenceEquals(fill.Background, Missum.App.Controls.NativeThemeBrushes.Text);
        report["stop"] = await CaptureWindowAsync("processes-2-stop.png");
        // Nothing really runs here: the stop is refused with a notice and the button comes back.
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(rows[0].Stop)
            .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await Task.Delay(700);
        checks["refusedStopComesBack"] = rows[0].Stop.IsEnabled && _stoppingProcesses.Count == 0;

        OpenBackgroundProcess(rows[0].Entry);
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
        checks["finishedRemoved"] = BackgroundProcessesSummaryCount.Text == "2" && !_processRows.ContainsKey(build.Id) && BackgroundProcessesPanel.Visibility == Visibility.Visible;
        Finish(tests);
        Finish(image);
        await Task.Delay(300);
        // The entry stays visible with 0; so does Quellen without sources.
        checks["zeroWhenEmpty"] = BackgroundProcessesPanel.Visibility == Visibility.Visible && BackgroundProcessesSummaryCount.Text == "0"
            && BackgroundProcessesList.Visibility == Visibility.Collapsed;
        checks["sourcesZero"] = SourcesPanel.Visibility == Visibility.Visible && SourcesSummaryCount.Text == "0";
        report["empty"] = await CaptureWindowAsync("processes-4-empty.png");

        // A process that ends within five seconds never appears; one that runs on appears without any further event.
        AssistantToolStep Fresh(string id) => Step(id, "coding.command", new { command = "git status" }, "", "running") with { StartedAt = DateTimeOffset.UtcNow };
        var brief = Fresh("smoke-brief");
        Show([brief]);
        checks["briefHidden"] = BackgroundProcessesSummaryCount.Text == "0" && _processRows.Count == 0;
        await Task.Delay(500);
        Finish(brief);
        Show([Fresh("smoke-long")]);
        await Task.Delay(4000);
        checks["hiddenBeforeFiveSeconds"] = BackgroundProcessesSummaryCount.Text == "0" && _processRows.Count == 0;
        await Task.Delay(1500);
        checks["shownAfterFiveSeconds"] = BackgroundProcessesSummaryCount.Text == "1" && _processRows.Keys.SequenceEqual(["smoke-long"]);

        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-processes-validation.json"),
            JsonSerializer.Serialize(report, SmokeJsonIndented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Hintergrundprozess-Smoke fehlgeschlagen: " + string.Join(", ", failed));
    }
}
