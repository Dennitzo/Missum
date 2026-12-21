using System.Text.Json;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.App.Controls;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_SHOWCASE=&lt;content.json&gt;: isolated, opt-in showcase for screenshots. Creates a project and a
/// session from the file (chat text, tool calls, work plan, subagents, changes, context use, running state),
/// writes showcase.png (the app window) and native-showcase.json into the data folder and leaves the window open.
/// Started by windows\showcase-screenshot.ps1, which describes the file format.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task ShowShowcaseSmokeAsync(string contentPath)
    {
        var isolatedRoot = Environment.GetEnvironmentVariable("ASSISTANT_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")) || string.IsNullOrWhiteSpace(isolatedRoot)
            || Environment.GetEnvironmentVariable("ASSISTANT_DISABLE_RUNTIME_AUTOSTART") != "1")
            throw new InvalidOperationException("Der Showcase ist ausschließlich im isolierten Smoke-Profil ohne Modellstart erlaubt.");
        var spec = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(contentPath, _lifetime.Token));
        int Int(JsonElement value, string name, int fallback) => int.TryParse(S(value, name), out var number) ? number : fallback;
        bool Flag(JsonElement value, string name, bool fallback) => S(value, name) is { Length: > 0 } text ? text == "True" : fallback;
        ApplyShowcaseScale(Int(spec, "windowWidth", 1440), Int(spec, "windowHeight", 860),
            double.TryParse(S(spec, "scale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale) ? Math.Clamp(scale, 1, 4) : 1);

        // The project folder lives next to the isolated data folder and is removed with it.
        var mode = S(spec, "chatMode", "claudescience");
        var workspace = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(isolatedRoot).TrimEnd('\\'))!, S(spec, "project", "Project"));
        Directory.CreateDirectory(workspace);
        await NavigateAsync("session.projectCreate", new { workspacePath = workspace, chatMode = mode });
        await WaitForAsync(() => _session != Guid.Empty && _mode == mode, "Die Showcase-Sitzung wurde nicht angelegt");
        var session = _session;
        var chats = App.Current.GetService<IChatRepository>();
        if (S(spec, "title") is { Length: > 0 } title) await chats.RenameSessionAsync(session, title, _lifetime.Token);

        var paragraphs = Items(spec, "paragraphs").Select(item => item.GetString() ?? "").ToArray();
        var content = string.Join("\n\n", paragraphs);
        int OffsetAfter(int paragraph) => paragraph <= 0 ? 0 : paragraph >= paragraphs.Length ? content.Length
            : string.Join("\n\n", paragraphs.Take(paragraph)).Length + 2;
        var running = Flag(spec, "running", true);
        var now = DateTimeOffset.UtcNow;
        var started = now.AddMinutes(-Int(spec, "minutesRunning", 47));
        var prompt = S(spec, "prompt");
        var user = await chats.AddMessageAsync(session, ChatRole.User, prompt, MessageStatus.Completed, cancellationToken: _lifetime.Token);
        var status = running ? MessageStatus.Streaming : MessageStatus.Completed;
        var message = await chats.AddMessageAsync(session, ChatRole.Assistant, content, status, cancellationToken: _lifetime.Token);

        static string? Json(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null
            ? field.GetRawText() : null;
        var tools = Items(spec, "tools");
        var steps = tools.Select((tool, index) =>
        {
            var at = started.AddSeconds((index + 1) * 40);
            var toolStatus = S(tool, "status", "completed");
            return new AssistantToolStep("showcase-" + index, S(tool, "tool"), toolStatus, InputJson: Json(tool, "input") ?? "{}",
                OutputJson: Json(tool, "output"), ContentOffset: OffsetAfter(Int(tool, "afterParagraph", 0)), StartedAt: at,
                CompletedAt: toolStatus == "completed" ? at.AddSeconds(2) : null, UpdatedAt: now);
        }).ToList();

        var children = Items(spec, "subagents").Select((child, index) =>
        {
            var agentId = "showcase-agent-" + index;
            var childSteps = S(child, "sourceUrl") is { Length: > 0 } url
                ? new object[] { new { id = "showcase-child-fetch-" + index, tool = "web.fetch", agentId, status = "completed", updatedAt = now,
                    inputJson = JsonSerializer.Serialize(new { url }),
                    outputJson = JsonSerializer.Serialize(new { url, title = S(child, "sourceTitle", url), found = true, isUntrusted = true, retrievedAt = now }) } }
                : [];
            var childRunning = Flag(child, "running", running);
            return new
            {
                sessionId = session, agentId, runId = Guid.NewGuid(), title = S(child, "title"),
                status = childRunning ? "running" : "completed", isRunning = childRunning, resultDelivered = !childRunning,
                contextUsed = Int(child, "contextUsed", 24_000), contextLimit = Int(child, "contextLimit", 131_072),
                generationState = childRunning ? "generating" : "idle", generatedTokens = 640, generationUpdatedAt = now,
                messages = new object[]
                {
                    new { id = Guid.NewGuid(), sessionId = session, role = "user", status = "completed", content = S(child, "title"), createdAt = now.AddMinutes(-6), updatedAt = now.AddMinutes(-6) },
                    new { id = Guid.NewGuid(), sessionId = session, role = "assistant", status = childRunning ? "streaming" : "completed", content = S(child, "reply"),
                        createdAt = now.AddMinutes(-6), updatedAt = now, toolSteps = childSteps },
                },
            };
        }).ToArray();
        await chats.UpdateMessageWithToolStepsAsync(message.Id, content, status, steps, _lifetime.Token);

        // Each subagent appears in the chat where it was started (subagentAfterParagraph) and as a tab.
        var parentSteps = steps.Select(step => JsonSerializer.SerializeToElement(step, JsonOptions)).ToList();
        for (var index = 0; index < children.Length; index++)
        {
            var offset = OffsetAfter(Int(spec, "subagentAfterParagraph", paragraphs.Length));
            parentSteps.Add(JsonSerializer.SerializeToElement(new
            {
                id = "showcase-spawn-" + index, tool = "subagent.spawn", status = "completed", contentOffset = offset,
                inputJson = JsonSerializer.Serialize(new { task = children[index].title }),
                outputJson = JsonSerializer.Serialize(new { children[index].agentId, children[index].runId }),
            }, JsonOptions));
            parentSteps.Add(JsonSerializer.SerializeToElement(new
            {
                id = "showcase-delegate-" + index, tool = "subagent", children[index].agentId, children[index].status, contentOffset = offset,
                inputJson = JsonSerializer.Serialize(new { task = children[index].title }), outputJson = JsonSerializer.Serialize(children[index], JsonOptions),
            }, JsonOptions));
        }

        var state = _snapshot.Clone().Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        state["activeSessionId"] = JsonSerializer.SerializeToElement(session);
        state["chatMode"] = JsonSerializer.SerializeToElement(mode);
        state["isRunning"] = JsonSerializer.SerializeToElement(running);
        state["isAiBusy"] = JsonSerializer.SerializeToElement(running);
        state["runMessageId"] = JsonSerializer.SerializeToElement(message.Id);
        state["generationState"] = JsonSerializer.SerializeToElement(running ? "generating" : "idle");
        state["contextUsed"] = JsonSerializer.SerializeToElement(Int(spec, "contextUsed", 0));
        state["contextLimit"] = JsonSerializer.SerializeToElement(Int(spec, "contextLimit", 262_144));
        state["subagents"] = JsonSerializer.SerializeToElement(children, JsonOptions);
        state["messages"] = JsonSerializer.SerializeToElement(new object[]
        {
            new { id = user.Id, sessionId = session, role = "user", status = "completed", content = prompt, createdAt = started.AddSeconds(-5), updatedAt = started.AddSeconds(-5) },
            new { id = message.Id, sessionId = session, role = "assistant", status = running ? "streaming" : "completed", content,
                createdAt = started, updatedAt = now, toolSteps = parentSteps },
        }, JsonOptions);
        // The snapshot was read before the rename: show the new title in the sidebar too.
        if (S(spec, "title") is { Length: > 0 } sessionTitle && state.TryGetValue("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
            state["sessions"] = JsonSerializer.SerializeToElement(sessions.EnumerateArray().Select(entry =>
            {
                if (S(entry, "id") != session.ToString("D")) return entry;
                var fields = entry.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
                fields["title"] = JsonSerializer.SerializeToElement(sessionTitle);
                return JsonSerializer.SerializeToElement(fields, JsonOptions);
            }), JsonOptions);
        state["workingPlan"] = JsonSerializer.SerializeToElement(new
        {
            updatedAt = now,
            storedSteps = Items(spec, "plan").Select((step, index) => new { id = "plan-" + index, title = S(step, "title"), status = S(step, "status", "pending") }),
            storedAcceptanceCriteria = Array.Empty<object>(),
        }, JsonOptions);
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(state));
        RenderMessagesNow();

        var changes = Items(spec, "changes");
        if (changes.Length > 0)
        {
            var run = Guid.NewGuid();
            _changeReceiptState.ObserveStarted(session, message.Id, 0, run);
            UpdateChangesSummary(JsonSerializer.SerializeToElement(new
            {
                sessionId = session, messageId = message.Id, runId = run, revision = 1,
                files = changes.Select(file => new { path = S(file, "path"), addedLines = Int(file, "added", 0), removedLines = Int(file, "removed", 0), isBinary = false }),
            }, JsonOptions));
        }
        _lastHeaderSecond = -1;
        UpdateRunDurations();
        ScrollConversationToLatest();
        await Task.Delay(2500);
        ScrollConversationToLatest();
        await Task.Delay(800);
        var shot = await CaptureWindowAsync("showcase.png");
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-showcase.json"), JsonSerializer.Serialize(new
        {
            shot, sources = SourcesSummaryCount.Text, processes = BackgroundProcessesSummaryCount.Text,
            context = ContextRing.Value, subagents = _subagents.Count, planSteps = _inspectorWorkingPlanView.StepCount,
        }, SmokeJsonIndented));
    }
    /// <summary>
    /// Lays the window out at width x height but renders it scale times as large: a sharper picture than the
    /// monitor's own scaling gives. The system caption buttons do not scale, so they are hidden and drawn as XAML.
    /// </summary>
    private void ApplyShowcaseScale(int width, int height, double scale)
    {
        if (App.Current.MainWindow is not { } window) return;
        window.AppWindow.Resize(SmokeWindowSize((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        if (scale <= 1 || window.Content is not Grid root) return;
        // Without the system title bar its caption buttons (drawn unscaled) disappear; the window keeps its border.
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(true, false);
        // The layout fills exactly the client area, which is a little smaller than the window.
        var monitorScale = XamlRoot?.RasterizationScale ?? 1;
        var client = window.AppWindow.ClientSize;
        root.Width = client.Width / monitorScale / scale; root.Height = client.Height / monitorScale / scale;
        root.HorizontalAlignment = HorizontalAlignment.Left; root.VerticalAlignment = VerticalAlignment.Top;
        root.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
        root.RasterizationScale = scale * monitorScale;
        // A focused menu entry would show its keyboard focus frame in the picture.
        IsTabStop = true;
        Focus(FocusState.Programmatic);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        foreach (var glyph in new[] { "\uE921", "\uE922", "\uE8BB" })
            buttons.Children.Add(new Border
            {
                Width = 46, Height = 32,
                Child = new FontIcon { Glyph = glyph, FontSize = 10, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Foreground = NativeThemeBrushes.Text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            });
        Canvas.SetZIndex(buttons, 1000);
        root.Children.Add(buttons);
    }
}
