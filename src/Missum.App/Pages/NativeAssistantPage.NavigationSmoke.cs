using System.Text.Json;
using Missum.App.Controls;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    // Runs only in the isolated portable smoke profile, on the real WinUI thread.
    // Returning to A must not reuse a footer still parented to A's discarded bubble.
    private async Task<int> VerifyMessageNavigationSmokeAsync()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPUTERUSE") is { Length: > 0 } computerDirectory)
        {
            await VerifyComputerUseScenarioSmokeAsync(computerDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_OPENPROJECT") is { Length: > 0 } projectDirectory)
        {
            // Manual test instance: opens a Codex chat in this project folder without a folder
            // dialog and leaves the app to the tester.
            await NavigateAsync("session.projectCreate", new { workspacePath = Path.GetFullPath(projectDirectory), chatMode = "coding" });
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPANY") is { Length: > 0 } companyDirectory)
        {
            await VerifyCompanySmokeAsync(companyDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPANYSETUP") is { Length: > 0 } companySetupDirectory)
        {
            await VerifyCompanySetupSmokeAsync(companySetupDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_MOVEDPROJECT") is { Length: > 0 } movedProjectDirectory)
        {
            await VerifyMovedProjectSmokeAsync(movedProjectDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_COMPANYPROJECTS") is { Length: > 0 } companyProjectsDirectory)
        {
            await VerifyCompanyProjectsSmokeAsync(companyProjectsDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_BROWSERUSE") is { Length: > 0 } browserDirectory)
        {
            await VerifyBrowserUseSmokeAsync(browserDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_LIQUIDGLASS") is { Length: > 0 } glassDirectory)
        {
            await VerifyLiquidGlassSmokeAsync(glassDirectory);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "glass-hover")
        {
            await VerifyLiquidGlassHoverAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_TOOLMENU") == "1")
        {
            await VerifyToolMenuSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_PROCESSES") == "1")
        {
            await VerifyProcessesSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_PUBLICATIONBUILD") == "1")
        {
            await VerifyPublicationBuildSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_LEANNET") is { Length: > 0 } leanProject)
        {
            if (leanProject == "growing") await VerifyGrowingLeanNetSmokeAsync();
            else await VerifyLeanNetSmokeAsync(leanProject);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_SECTIONTAB") == "1")
        {
            await VerifySectionTabSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_MODELHUB") == "1")
        {
            await VerifyModelHubSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_MODELHUB") == "context")
        {
            await VerifyModelHubContextSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_MEETINGS") is "live-host" or "live-guest")
        {
            await VerifyMeetingsLiveAsync(Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_MEETINGS") == "live-host");
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_LLAMACARD") == "1")
        {
            await VerifyLlamaRuntimeCardSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_MEETINGS") == "1")
        {
            await VerifyMeetingsSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "continuation")
        {
            await VerifyContinuationSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "computer-use")
        {
            await VerifyComputerUseSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") is "plan-mode" or "science-plan-mode")
        {
            var mode = Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "science-plan-mode"
                ? Missum.Core.Models.ChatMode.ClaudeScience : Missum.Core.Models.ChatMode.Coding;
            await VerifyPlanModeInteractionSmokeAsync(mode);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "composer-attachments")
        {
            await VerifyComposerAttachmentsSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "science-project")
        {
            await VerifyScienceProjectCreationSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "model-picker")
        {
            await VerifyModelPickerSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "prompt-identity")
        {
            var identitySnapshot = _snapshot.Clone();
            await VerifyPromptIdentitySmokeAsync(identitySnapshot);
            await VerifyPromptTimelineLazyNavigationSmokeAsync(identitySnapshot);
            await VerifyInspectorSidebarSmokeAsync(identitySnapshot);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "inspector-appearance")
        {
            await VerifyInspectorSidebarSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "inspector-sidebar")
        {
            var snapshot = _snapshot.Clone();
            await VerifyWorkingPlanSmokeAsync(snapshot);
            await VerifyInspectorSidebarSmokeAsync(snapshot);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "working-plan")
        {
            await VerifyWorkingPlanSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "running-switch")
        {
            await VerifyRunningSessionSwitchSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "chat-tail")
        {
            var snapshot = _snapshot.Clone();
            await VerifyCurrentChatTailSmokeAsync(snapshot);
            await VerifyToolTabSmokeAsync(snapshot);
            await VerifyTextBlockStabilitySmokeAsync(snapshot);
            await VerifyThinkingIndicatorSmokeAsync(snapshot);
            await VerifyConversationAutoScrollSmokeAsync(snapshot);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "lazy-load")
        {
            await VerifyLazyLoadSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "sidebar-text")
        {
            // The left sidebar writes projects in the same text color as sessions and the right sidebar, dark and light.
            if (!IsMessageFooterSmoke) throw new InvalidOperationException("Isoliertes Testprofil erforderlich.");
            await Task.Delay(1_500, _lifetime.Token);
            var node = System.Text.Json.Nodes.JsonNode.Parse(_snapshot.GetRawText())!.AsObject();
            var sessionId = Guid.NewGuid();
            node["sessions"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                { ["id"] = sessionId.ToString("D"), ["title"] = "Sitzung im Projekt", ["updatedAt"] = DateTimeOffset.UtcNow.ToString("O") });
            node["sessionGroups"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["id"] = Guid.NewGuid().ToString("D"), ["name"] = "Projekt mit Sitzung",
                    ["sessionIds"] = new System.Text.Json.Nodes.JsonArray(sessionId.ToString("D")) },
                new System.Text.Json.Nodes.JsonObject { ["id"] = Guid.NewGuid().ToString("D"), ["name"] = "Leeres Projekt",
                    ["sessionIds"] = new System.Text.Json.Nodes.JsonArray() });
            using var sidebarDocument = JsonDocument.Parse(node.ToJsonString());
            _snapshot = sidebarDocument.RootElement.Clone();
            var themes = new List<object>();
            foreach (var theme in new[] { Missum.Core.Models.AppTheme.Dark, Missum.Core.Models.AppTheme.Light })
            {
                App.Current.ApplyTheme(theme);
                await Task.Delay(500, _lifetime.Token);
                RenderSidebar();
                await Task.Delay(700, _lifetime.Token);
                static string Hex(Windows.UI.Color? color) => color is { } value ? $"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}" : "";
                var expected = Hex(NativeThemeBrushes.Resource("MissumTextBrush", 230).Color);
                var texts = new List<TextBlock>();
                void Collect(DependencyObject parent)
                {
                    for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
                    {
                        var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
                        // Icon glyphs (private use area) keep their icon colors; only written text is compared.
                        if (child is TextBlock block && block.Text.Length > 0 && block.Visibility == Visibility.Visible
                            && !(block.Text.Length == 1 && block.Text[0] is >= '\uE000' and <= '\uF8FF')) texts.Add(block);
                        Collect(child);
                    }
                }
                Collect(Sidebar);
                var entries = texts.Select(block => new { block.Text,
                    Color = Hex((block.Foreground as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color) })
                    .Append(new { Text = "Such-Icon", Color = Hex((SidebarSearchIcon.Foreground as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color) }).ToArray();
                themes.Add(new { theme = theme.ToString(), expected, entries });
                await SpeechMarkPixelsOnScreenAsync($"native-sidebar-text-{theme.ToString().ToLowerInvariant()}-validation.png");
                var different = entries.Where(entry => entry.Color != expected).ToArray();
                await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-sidebar-text-validation.json"),
                    JsonSerializer.Serialize(themes), _lifetime.Token);
                if (different.Length > 0)
                    throw new InvalidOperationException($"Abweichende Schriftfarbe in der linken Seitenleiste ({theme}): "
                        + string.Join(", ", different.Select(entry => entry.Text + " " + entry.Color)));
            }
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "composer-rim")
        {
            // The prompt field's border: the accent color all around while it is active, at rest the gradient rim
            // of Liquid Glass (or the plain stroke of the classic look).
            if (!IsMessageFooterSmoke) throw new InvalidOperationException("Isoliertes Testprofil erforderlich.");
            await Task.Delay(1_500, _lifetime.Token);
            Composer.Focus(FocusState.Programmatic);
            await Task.Delay(600, _lifetime.Token);
            var activeRim = ComposerSurface.BorderBrush;
            await SpeechMarkPixelsOnScreenAsync("native-composer-rim-1-active-validation.png");
            SearchBox.Visibility = Visibility.Visible;
            SearchBox.Focus(FocusState.Programmatic);
            await Task.Delay(600, _lifetime.Token);
            var restRim = ComposerSurface.BorderBrush;
            await SpeechMarkPixelsOnScreenAsync("native-composer-rim-2-rest-validation.png");
            var glass = App.Current.IsLiquidGlassEnabled;
            var report = new { glass, active = activeRim?.GetType().Name, rest = restRim?.GetType().Name,
                restIsGlassRim = ReferenceEquals(restRim, ComposerGlassRim()) };
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-composer-rim-validation.json"),
                JsonSerializer.Serialize(report), _lifetime.Token);
            if (activeRim is not Microsoft.UI.Xaml.Media.SolidColorBrush) throw new InvalidOperationException("Das aktive Promptfeld trägt keinen einfarbigen Akzentrahmen.");
            if (glass && !report.restIsGlassRim) throw new InvalidOperationException("Das ruhende Promptfeld zeigt unter Liquid Glass nicht den Verlaufsrahmen.");
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "speech-mark")
        {
            await VerifySpeechMarkLeavesFinishedTextSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "reasoning-toggle")
        {
            await VerifyReasoningToggleSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "slow-reveal")
        {
            await VerifySlowStreamingRevealSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "streaming-reveal")
        {
            // Paced, formula-prepared, fading answer text plus the existing streaming checks it touches.
            var snapshot = _snapshot.Clone();
            var priorRevealFixture = _selectionInputSmokeActive;
            _selectionInputSmokeActive = true;
            try
            {
                await VerifyStreamingRevealSmokeAsync(snapshot);
                await VerifyAnswerStreamingSmokeAsync(snapshot);
                await VerifyTextBlockStabilitySmokeAsync(snapshot);
                await VerifyMarkdownHeadingSmokeAsync(snapshot);
                await VerifyLooseMathSmokeAsync(snapshot);
                await VerifyBoxedMathSmokeAsync(snapshot);
                await VerifyStreamingMessageFooterSmokeAsync(snapshot);
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_CHAT_TAIL_FIXTURE")))
                    await VerifyCurrentChatTailSmokeAsync(snapshot);
            }
            finally { _selectionInputSmokeActive = priorRevealFixture; }
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "text-stability")
        {
            var snapshot = _snapshot.Clone();
            await VerifyToolTabSmokeAsync(snapshot);
            await VerifyTextBlockStabilitySmokeAsync(snapshot);
            await VerifyThinkingIndicatorSmokeAsync(snapshot);
            await VerifyConversationAutoScrollSmokeAsync(snapshot);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "static-thinking")
        {
            await VerifyThinkingIndicatorSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "compaction")
        {
            await VerifyCompactionReceiptSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "context-limit")
        {
            await VerifyContextLimitSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "speech-read-from")
        {
            await VerifyReadFromMenuSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "scrolling")
        {
            var scrollingSnapshot = _snapshot.Clone();
            var priorScrollingFixture = _selectionInputSmokeActive;
            _selectionInputSmokeActive = true;
            try
            {
                await VerifyConversationAutoScrollSmokeAsync(scrollingSnapshot);
                await VerifyStreamingMessageFooterSmokeAsync(scrollingSnapshot);
                await VerifyThinkingIndicatorSmokeAsync(scrollingSnapshot);
                await VerifyPromptTimelineLazyNavigationSmokeAsync(scrollingSnapshot);
            }
            finally { _selectionInputSmokeActive = priorScrollingFixture; }
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "expansion")
        {
            await VerifyToolExpansionDefaultsSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "steering")
        {
            await VerifySteeringPromptSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "deep-research")
        {
            await VerifyDeepResearchSmokeAsync(_snapshot.Clone());
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "deep-research-tools")
        {
            await VerifyDeepResearchToolsSmokeAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "palette")
            return await VerifyIconPaletteSmokeAsync();
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "sources")
        {
            await VerifySourceAutoloadSmokeAsync();
            await VerifySourcesSmokeAsync(_snapshot.Clone());
            return await VerifyIconPaletteSmokeAsync();
        }
        var original = _snapshot.Clone();
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "memory-notes")
            return await VerifyMemoryNotesPageSmokeAsync();
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "speech")
        {
            // Read-aloud mark only: footer audio actions and the accent underline of the spoken block.
            var priorSpeechFixture = _selectionInputSmokeActive;
            _selectionInputSmokeActive = true;
            try
            {
                await VerifyStreamingMessageFooterSmokeAsync(original);
                await VerifySpeechUnderlineSmokeAsync(original);
            }
            finally { _selectionInputSmokeActive = priorSpeechFixture; }
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "math")
        {
            await VerifyChatMathFixtureAsync(original);
            return 0;
        }
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_UI_RESPONSIVENESS") == "focused")
        {
            // Explicit dispatcher/clipboard regression scope. It never starts
            // the physical pointer driver or claims the full navigation smoke.
            var priorFixtureActive = _selectionInputSmokeActive;
            _selectionInputSmokeActive = true;
            try
            {
                await VerifySelectionClipboardSmokeAsync(original);
                await VerifyStreamingMessageFooterSmokeAsync(original);
                await VerifyThinkingIndicatorSmokeAsync(original);
                await VerifyToolExpansionDefaultsSmokeAsync(original);
                await VerifyDeepResearchSmokeAsync(original);
                await VerifySourcesSmokeAsync(original);
                await VerifyResponsivenessSmokeAsync(original);
            }
            finally
            {
                ApplyEvent("state.snapshot", original);
                RenderMessagesNow();
                _selectionInputSmokeActive = priorFixtureActive;
            }
            return 0;
        }
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var messageA = Guid.NewGuid();
        var messageB = Guid.NewGuid();
        var visits = 0;
        foreach (var (session, message, mode) in new[]
        {
            (sessionA, messageA, "general"), (sessionB, messageB, "coding"),
            (sessionA, messageA, "general"), (sessionB, messageB, "coding"),
            (sessionA, messageA, "general"),
        })
        {
            var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
            snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(session);
            snapshot["chatMode"] = JsonSerializer.SerializeToElement(mode);
            snapshot["messages"] = JsonSerializer.SerializeToElement(new object[] { new { id = Guid.NewGuid(), sessionId = session, role = "user", content = "Ein einzelner Prompt",
                status = "completed", createdAt = DateTimeOffset.UtcNow.AddSeconds(-1), updatedAt = DateTimeOffset.UtcNow.AddSeconds(-1) }, new
            {
                id = message, sessionId = session, role = "assistant", content = "Navigation smoke",
                status = "completed", createdAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow,
            } }, JsonOptions);
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            var key = message.ToString();
            var bubble = _messageViews[key].View;
            if (_messageActionViews.Count != 2 || _messageActionViews[key].Panel.Parent != MessageBody(bubble))
                throw new InvalidOperationException("Message footer has an invalid visual owner after navigation.");
            if (PromptTimeline.Visibility != Microsoft.UI.Xaml.Visibility.Visible || _promptTimelineMarkers.Count != 1)
                throw new InvalidOperationException("The timeline must display even a single prompt after navigation.");
            var userActions = _messageActionViews.Values.Single(view => !view.IsAssistant);
            if (userActions.Panel.Visibility != Microsoft.UI.Xaml.Visibility.Visible || !userActions.Read.IsEnabled || !userActions.Copy.IsEnabled)
                throw new InvalidOperationException("User messages lack working copy/read footer actions.");
            visits++;
        }
        VerifySharedSidebarSmoke();
        // A multiline Windows prompt appears only once its normalized repository
        // content arrives; replaying that same durable ID must not add a marker.
        var multilinePrompt = "Forschungsfrage\r\n\r\nPrüfe die Feldgleichungen.\rNächster Absatz.";
        var promptCountBeforeCommit = _promptTimelineMarkers.Count;
        var committedPromptId = Guid.NewGuid().ToString();
        ApplyEvent("conversation.messageCommitted", JsonSerializer.SerializeToElement(new
        {
            sessionId = _session,
            message = new { id = committedPromptId, sessionId = _session, role = "user",
                content = Missum.Core.Chat.ChatContentSanitizer.Sanitize(multilinePrompt), status = "completed", createdAt = DateTimeOffset.UtcNow.ToString("O") }
        }));
        RenderMessagesNow();
        ApplyEvent("conversation.messageCommitted", JsonSerializer.SerializeToElement(new
        {
            sessionId = _session,
            message = _messages[committedPromptId],
        }));
        RenderMessagesNow();
        if (_messages.Keys.Any(id => id.StartsWith("pending:", StringComparison.Ordinal))
            || !_messageViews.ContainsKey(committedPromptId) || _promptTimelineMarkers.Count != promptCountBeforeCommit + 1)
            throw new InvalidOperationException("A persisted multiline research prompt was missing or duplicated after replay.");
        _messages.Remove(committedPromptId);
        RenderMessagesNow();
        // Exercise actual native controls for the streaming-to-completed transition.
        var activeId = messageA.ToString();
        var active = _messages[activeId].Deserialize<Dictionary<string, JsonElement>>()!;
        active["status"] = JsonSerializer.SerializeToElement("streaming");
        active["content"] = JsonSerializer.SerializeToElement("Ein gestreamter Absatz");
        var activeMessage = JsonSerializer.SerializeToElement(active);
        var body = MessageBody(_messageViews[activeId].View);
        UpdateMessageBlocks(activeId, activeMessage, body);
        UpdateMessageActions(activeId, activeMessage);
        if (_messageActionViews[activeId].Panel.Visibility != Microsoft.UI.Xaml.Visibility.Visible
            || !_messageActionViews[activeId].Copy.IsEnabled || !_messageActionViews[activeId].Read.IsEnabled)
            throw new InvalidOperationException("The streaming message footer must expose copy and read-aloud before completion.");
        var header = MessageBlock(activeId, "header")!;
        UpdateMessageHeader(header, activeMessage);
        var label = (TextBlock)((StackPanel)header).Children[0];
        if (!label.Text.StartsWith("In Bearbeitung seit ", StringComparison.Ordinal) || label.Text.Contains("Token", StringComparison.Ordinal))
            throw new InvalidOperationException("The active header must display elapsed time without token counts or status prefixes.");
        var stable = label.Text;
        active["content"] = JsonSerializer.SerializeToElement("Ein gestreamter Absatz mit weiteren Wörtern");
        UpdateMessageBlocks(activeId, JsonSerializer.SerializeToElement(active), body);
        if (label.Text != stable) throw new InvalidOperationException("A text delta reset the generation header.");
        AssertChatCursorAbsent(body);
        active["status"] = JsonSerializer.SerializeToElement("completed");
        UpdateMessageBlocks(activeId, JsonSerializer.SerializeToElement(active), body);
        UpdateMessageActions(activeId, JsonSerializer.SerializeToElement(active));
        if (_messageActionViews[activeId].Panel.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
            throw new InvalidOperationException("Completion did not restore the message footer actions.");
        AssertChatCursorAbsent(body);
        if (!label.Text.Contains("Uhr ·", StringComparison.Ordinal) || !label.Text.EndsWith("lang gearbeitet", StringComparison.Ordinal))
            throw new InvalidOperationException("Completion did not finalize the header.");
        // The preceding assertions deliberately projected a temporary message
        // directly. Commit that fixture source before an await lets the normal
        // render timer reconcile it; otherwise the timer correctly restores the
        // old source and removes the manually attached receipt under capture.
        _messages[activeId] = JsonSerializer.SerializeToElement(active);
        RenderMessagesNow();
        _messagesDirty = false;
        body = MessageBody(_messageViews[activeId].View);
        var readInput = JsonSerializer.SerializeToElement(new { path = "src/example.cs", startLine = 10 });
        var readOutput = JsonSerializer.SerializeToElement(new { path = "src/example.cs", totalLines = 500, startLine = 10, content = "10: var x = 1;\n11: return x;\n", truncated = true });
        var summary = ToolStepView.ToolSummary("coding.read", readInput, readOutput);
        if (!summary.Contains("example.cs", StringComparison.Ordinal) || !summary.Contains("2 Zeilen gelesen (10–11)", StringComparison.Ordinal) || summary.Contains("500 Zeilen gelesen", StringComparison.Ordinal))
            throw new InvalidOperationException("A partial read must report returned lines, not the total file size.");
        foreach (var expandByDefault in new[] { false, true })
        foreach (var tool in new[] { "coding.read", "assistant.reasoning", "assistant.progress" })
        {
            var stepView = new ToolStepView(expandByDefault);
            var step = JsonSerializer.SerializeToElement(new { tool, status = "running", detail = "Erster Abschnitt" });
            stepView.Update(step);
            if (tool is "assistant.reasoning" or "assistant.progress")
            {
                // Activity rows are deliberately non-disclosable, regardless of
                // the expansion preference; normal tool receipts retain it.
                stepView.SetExpanded(true);
                stepView.Update(JsonSerializer.SerializeToElement(new { tool, status = "completed", detail = "Vollständiger Abschnitt" }));
                if (stepView.IsExpanded || stepView.HasActivityDisclosure)
                    throw new InvalidOperationException("Activity rows must stay collapsed without a disclosure button.");
                continue;
            }
            if (stepView.IsExpanded != expandByDefault)
                throw new InvalidOperationException("The expansion preference must apply to tool receipts.");
            stepView.SetExpanded(!expandByDefault);
            stepView.Update(JsonSerializer.SerializeToElement(new { tool, status = "completed", detail = "Vollständiger Abschnitt" }));
            if (stepView.IsExpanded == expandByDefault)
                throw new InvalidOperationException("A step update must preserve the user's manual disclosure choice.");
        }
        var receipt = new ToolStepView();
        body.Children.Add(receipt);
        var receiptData = JsonSerializer.SerializeToElement(new { tool = "coding.read", status = "completed", inputJson = readInput.GetRawText(), outputJson = readOutput.GetRawText() });
        receipt.Update(receiptData, 87);
        receipt.SetExpanded(true);
        receipt.Measure(new Windows.Foundation.Size(700, double.PositiveInfinity));
        if (receipt.DesiredSize.Height < 100 || receipt.DesiredSize.Width > 700)
            throw new InvalidOperationException("The expanded receipt does not fit the available chat width.");
        var expandedHeight = receipt.DesiredSize.Height;
        receipt.SetExpanded(false);
        receipt.Measure(new Windows.Foundation.Size(700, double.PositiveInfinity));
        if (receipt.DesiredSize.Height >= expandedHeight)
            throw new InvalidOperationException("Collapsing a receipt did not release its details.");
        receipt.SetExpanded(true);
        receipt.Update(receiptData, 88);
        receipt.Measure(new Windows.Foundation.Size(700, double.PositiveInfinity));
        if (receipt.DesiredSize.Height < expandedHeight)
            throw new InvalidOperationException("Updating a receipt lost the disclosure state.");
        if (ConversationScroll.Padding.Left != ConversationScroll.Padding.Right)
            throw new InvalidOperationException("Conversation margins are not symmetrical.");
        var python = "import math\n# Fachliche Berechnung\nvalue = math.sqrt(4)\nprint(value)";
        var scienceReceipt = new ToolStepView(true);
        body.Children.Add(scienceReceipt);
        scienceReceipt.Update(JsonSerializer.SerializeToElement(new { tool = "research.code.write", status = "completed",
            inputJson = JsonSerializer.Serialize(new { projectId = "research-smoke", path = "calculation.py", content = python }),
            outputJson = JsonSerializer.Serialize(new { success = true, file = "calculation.py" }) }));
        scienceReceipt.Measure(new Windows.Foundation.Size(700, double.PositiveInfinity));
        scienceReceipt.UpdateLayout();
        var pythonBlock = Descendants(scienceReceipt).OfType<TextBlock>().SingleOrDefault(text =>
            string.Concat(text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(run => run.Text)) == python);
        if (pythonBlock is null || pythonBlock.FontFamily.Source != "Cascadia Mono" || pythonBlock.Inlines.Count < 4
            || Descendants(scienceReceipt).OfType<Missum.App.Controls.NativeToolResultView>().Count() != 1)
            throw new InvalidOperationException("Python research input must use the shared native code card and syntax colors.");
        await SaveMathPreviewAsync(scienceReceipt, "native-python-receipt-preview.png");
        scienceReceipt.SetExpanded(false);
        scienceReceipt.Measure(new Windows.Foundation.Size(700, double.PositiveInfinity));
        if (scienceReceipt.DesiredSize.Height > 80)
            throw new InvalidOperationException("A collapsed scientific code receipt is not compact.");
        body.Children.Remove(scienceReceipt);
        // Every part runs even when an earlier one failed, so one smoke names all parts that no longer hold.
        var failedParts = new List<string>();
        // How long each part took: the report shows where the time of a smoke goes.
        var partTimes = new List<object>();
        var partsStarted = System.Diagnostics.Stopwatch.StartNew();
        async Task Part(string name, Func<Task> part)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var passed = true;
            try { await part(); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                passed = false;
                failedParts.Add(name + ": " + exception.Message + SmokeFailureOrigin(exception));
                _selectionInputSmokeActive = false;
                ApplyEvent("state.snapshot", original); RenderMessagesNow(); UpdateLayout();
            }
            partTimes.Add(new { name, seconds = Math.Round(started.Elapsed.TotalSeconds, 1), passed });
        }
        await Part(nameof(VerifyConversationSelectionSmokeAsync), () => VerifyConversationSelectionSmokeAsync());
        await Part(nameof(VerifyComposerFooterSmokeAsync), () => VerifyComposerFooterSmokeAsync());
        await Part(nameof(VerifyMathRenderingSmokeAsync), () => VerifyMathRenderingSmokeAsync(body));
        await Part(nameof(VerifyMarkdownTableSmokeAsync), () => VerifyMarkdownTableSmokeAsync(body));
        await Part(nameof(VerifyMarkdownHeadingSmokeAsync), () => VerifyMarkdownHeadingSmokeAsync(original));
        await Part(nameof(VerifyLooseMathSmokeAsync), () => VerifyLooseMathSmokeAsync(original));
        await Part(nameof(VerifyBoxedMathSmokeAsync), () => VerifyBoxedMathSmokeAsync(original));
        await Part(nameof(VerifyAnswerStreamingSmokeAsync), () => VerifyAnswerStreamingSmokeAsync(original));
        await Part(nameof(VerifyStreamingMessageFooterSmokeAsync), () => VerifyStreamingMessageFooterSmokeAsync(original));
        await Part(nameof(VerifySelectionClipboardSmokeAsync), () => VerifySelectionClipboardSmokeAsync(original));
        // This part drives the real pointer and needs the foreground window: it fails on the user's own activity and
        // takes their mouse, so it runs only when asked for (windows\smoke.ps1 -PhysicalInput).
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_PHYSICAL_INPUT") == "1")
            await Part(nameof(VerifySelectionScrollSmokeAsync), () => VerifySelectionScrollSmokeAsync(original));
        await Part(nameof(VerifyThinkingIndicatorSmokeAsync), () => VerifyThinkingIndicatorSmokeAsync(original));
        await Part(nameof(VerifyToolExpansionDefaultsSmokeAsync), () => VerifyToolExpansionDefaultsSmokeAsync(original));
        await Part(nameof(VerifyDeepResearchSmokeAsync), () => VerifyDeepResearchSmokeAsync(original));
        await Part(nameof(VerifyToolIconColorsSmokeAsync), () => VerifyToolIconColorsSmokeAsync());
        await Part(nameof(VerifyContinuationSmokeAsync), () => VerifyContinuationSmokeAsync(original));
        await Part(nameof(VerifySourcesSmokeAsync), () => VerifySourcesSmokeAsync(original));
        await Part(nameof(VerifyTabRetentionSmokeAsync), () => VerifyTabRetentionSmokeAsync(original));
        object? callbackGuard = null;
        await Part(nameof(VerifyUiCallbackGuardSmokeAsync), async () => callbackGuard = await VerifyUiCallbackGuardSmokeAsync());
        await Part(nameof(VerifyNoticeSelectionSmokeAsync), () => VerifyNoticeSelectionSmokeAsync());
        await Part(nameof(VerifyArtifactImageSmokeAsync), () => VerifyArtifactImageSmokeAsync());
        await Part(nameof(VerifyArtifactPositionSmokeAsync), () => VerifyArtifactPositionSmokeAsync(original));
        if (callbackGuard is not null)
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-ui-callback-validation.json"),
                JsonSerializer.Serialize(callbackGuard));
        await Part(nameof(VerifyChangesReviewSmokeAsync), () => VerifyChangesReviewSmokeAsync());
        await Part(nameof(VerifyScienceViewsSmokeAsync), () => VerifyScienceViewsSmokeAsync());
        await Part(nameof(VerifySubagentSmokeAsync), () => VerifySubagentSmokeAsync(original));
        await Part(nameof(VerifyPlanetPaletteSmokeAsync), () => VerifyPlanetPaletteSmokeAsync());
        await Part(nameof(VerifyResponsivenessSmokeAsync), () => VerifyResponsivenessSmokeAsync(original));
        await Part(nameof(VerifyPagingSmokeAsync), () => VerifyPagingSmokeAsync(original));
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-ui-parts.json"), JsonSerializer.Serialize(new
        {
            processId = Environment.ProcessId, seconds = Math.Round(partsStarted.Elapsed.TotalSeconds, 1), parts = partTimes,
        }));
        if (failedParts.Count > 0)
            throw new InvalidOperationException($"{failedParts.Count} Teilprüfung(en) des UI-Smokes fehlgeschlagen:\n- " + string.Join("\n- ", failedParts));
        ApplyEvent("state.snapshot", original);
        RenderMessagesNow();
        return visits;
    }

    /// <summary>Where a failed smoke part threw: its first frame in this page (file and line when known).</summary>
    private static string SmokeFailureOrigin(Exception exception)
    {
        var frame = exception.StackTrace?.Split('\n').Select(static line => line.Trim())
            .FirstOrDefault(static line => line.Contains("NativeAssistantPage", StringComparison.Ordinal));
        return frame is null ? "" : " [" + (frame.Length > 220 ? frame[^220..] : frame) + "]";
    }

    private void VerifySharedSidebarSmoke()
    {
        var owner = _session;
        var beforeMessages = _messages.Keys.Order().ToArray();
        var previousDraft = Composer.Text;
        _rendering = true;
        Composer.Text = "Dieser Entwurf bleibt auf dem PC.";
        _rendering = false;
        var group = Guid.NewGuid();
        ApplyEvent("session.grouped", JsonSerializer.SerializeToElement(new
        {
            chatMode = _mode,
            sessions = new[] { new { id = owner, title = "Gemeinsam bearbeiteter Chat", chatMode = _mode } },
            sessionGroups = new[] { new { id = group, name = "Browserprojekt", workspacePath = "", isCollapsed = false,
                chatMode = _mode, sessionIds = new[] { owner } } },
            activeSessionId = Guid.NewGuid(), draft = "Dieser fremde Entwurf darf nicht übernommen werden.",
        }));
        ProjectsPanel.Measure(new Windows.Foundation.Size(288, double.PositiveInfinity));
        ProjectsPanel.UpdateLayout();
        var sidebarLabels = Descendants(ProjectsPanel).OfType<TextBlock>().Select(text => text.Text).ToArray();
        if (_session != owner || Composer.Text != "Dieser Entwurf bleibt auf dem PC."
            || !beforeMessages.SequenceEqual(_messages.Keys.Order())
            || !sidebarLabels.Contains("Browserprojekt") || !sidebarLabels.Contains("Gemeinsam bearbeiteter Chat"))
            throw new InvalidOperationException("A shared sidebar update must render the browser project without replacing the native conversation or draft. "
                + JsonSerializer.Serialize(new { ownerPreserved = _session == owner, draft = Composer.Text,
                    messagesPreserved = beforeMessages.SequenceEqual(_messages.Keys.Order()), sidebarLabels }));
        ApplyEvent("session.grouped", JsonSerializer.SerializeToElement(new { chatMode = "coding",
            sessions = Array.Empty<object>(), sessionGroups = Array.Empty<object>() }));
        if (!Descendants(ProjectsPanel).OfType<TextBlock>().Any(text => text.Text == "Browserprojekt"))
            throw new InvalidOperationException("Sidebar metadata from another chat mode replaced the native sidebar.");
        _rendering = true;
        Composer.Text = previousDraft;
        _rendering = false;
    }

    private void VerifySourcesSummarySmoke(int? expected = null)
    {
        var count = expected ?? SourceCount(_sessionSources.GetValueOrDefault(_session, []));
        var row = SourcesSummaryButton.Content as Grid;
        if (SourcesPanel.Children.Count != 1 || !ReferenceEquals(SourcesPanel.Children[0], SourcesSummaryButton)
            || row is null || row.Children.OfType<TextBlock>().Count() != 2
            || !row.Children.OfType<TextBlock>().Any(label => label.Text == "Quellen")
            || SourcesSummaryCount.Text != count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)
            || !ReferenceEquals(SourcesSummaryCount.Foreground, NativeThemeBrushes.Text)
            || Grid.GetColumn(SourcesSummaryCount) != 2
            || SourcesSummaryCount.HorizontalAlignment != HorizontalAlignment.Right
            || SourcesSummaryIcon.Glyph != "\uE774" || SourcesSummaryIcon.Opacity != 1
            || SourcesPanel.Visibility != Visibility.Visible
            || SourcesSummaryButton.Visibility != Visibility.Visible
            || SourcesSummaryButton.IsEnabled != (count > 0 && _session != Guid.Empty))
            throw new InvalidOperationException("The output overlay must show only its accessible Quellen summary with a right-aligned primary-color count.");
        VerifySidebarTextBrush(SourcesSummaryIcon.Foreground);
        if (Descendants(Inspector).OfType<TextBlock>().Any(label => label.Text is "Alle anzeigen" or "Noch keine Quellen")
            || Descendants(Inspector).OfType<TextBlock>().Count(label => label.Text == "Quellen") != 1)
            throw new InvalidOperationException("The output overlay must not duplicate the source heading, previews or all-sources link.");
        if (SourcesPanel.Parent is not StackPanel sections || !ReferenceEquals(ChangesSummaryButton.Parent, sections)
            || !ReferenceEquals(SubagentsSection.Parent, sections) || !ReferenceEquals(BackgroundProcessesPanel.Parent, sections)
            || sections.Children.IndexOf(BackgroundProcessesPanel) != sections.Children.IndexOf(ChangesSummaryButton) + 1
            || sections.Children.IndexOf(SourcesPanel) != sections.Children.IndexOf(BackgroundProcessesPanel) + 1
            || sections.Children.IndexOf(SubagentsSection) != sections.Children.IndexOf(SourcesPanel) + 1
            || sections.Children.IndexOf(InspectorWorkingPlanHost) != sections.Children.IndexOf(SubagentsSection) + 1)
            throw new InvalidOperationException("The inspector order must be Änderungen, Hintergrundprozesse, Quellen, Subagenten, Arbeitsplan.");
    }

    private async Task VerifySourcesSmokeAsync(JsonElement original)
    {
        var owner = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var webFixture = Environment.GetEnvironmentVariable("MISSUM_SOURCE_SMOKE_JSON_PATH");
        var actualWebResult = !string.IsNullOrWhiteSpace(webFixture) && File.Exists(webFixture) ? await File.ReadAllTextAsync(webFixture) : null;
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
        snapshot["chatMode"] = JsonSerializer.SerializeToElement("general");
        snapshot["documents"] = snapshot["attachments"] = JsonSerializer.SerializeToElement(Array.Empty<object>());
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = Guid.NewGuid(), sessionId = owner, role = "assistant", status = "streaming", content = "",
            createdAt = now, updatedAt = now, toolSteps = Enumerable.Range(0, 4).Select(index => new { id = "search-" + index, tool = "web.search", status = "completed",
                inputJson = JsonSerializer.Serialize(new { query = "Recherche " + index }),
                outputJson = actualWebResult ?? JsonSerializer.Serialize(new { results = new[] { new { title = "Wissenschaftliche Quelle " + index,
                    url = "https://example.org/source-" + index, thumbnailUrl = "https://example.org/preview.png" } } }),
                updatedAt = now.AddSeconds(index) }).ToArray() } });
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot)); RenderMessagesNow();
        if (_sessionSources[owner].Length != 4 || !_sessionSources[owner][0].Title.EndsWith('3')
            || !_sessionSources[owner].Select(action => action.Id).SequenceEqual(Enumerable.Range(0, 4).Reverse().Select(index => "search-" + index)))
            throw new InvalidOperationException("The source summary must retain the complete ordered source history for its overview tab.");
        VerifySourcesSummarySmoke(actualWebResult is null ? 4 : null);
        var attachment = JsonSerializer.SerializeToElement(new { id = "source-count-document", fileName = "Datensatz.csv" });
        if (SourceCount([
                new("count-search", "Websuche", ["https://example.org/shared", "https://example.org/second"], now),
                new("count-fetch", "Webseite", ["https://EXAMPLE.org/shared"], now),
                new("attachment:source-count-document", "Datensatz.csv", [], now, attachment),
                new("attachment:source-count-document", "Datensatz.csv", [], now, attachment)
            ]) != 3)
            throw new InvalidOperationException("The compact source count must deduplicate repeated URLs and attachments.");
        VerifySidebarTextBrush(((Grid)InspectorProjectRow.Content).Children.OfType<FontIcon>().Single().Foreground);
        if (((Grid)ChangesSummaryButton.Content).Children.OfType<Microsoft.UI.Xaml.Shapes.Path>().Single().Stroke
            is not Microsoft.UI.Xaml.Media.SolidColorBrush changesBrush || changesBrush.Color != NativeThemeBrushes.Text.Color)
            throw new InvalidOperationException("The changes icon must use the normal text color.");
        VerifyIconBrush(DictationIcon.Foreground, "speech");
        var parsedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsedTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectSourceUrls(JsonSerializer.Serialize(new { result = JsonSerializer.Serialize(new { results = new[] {
            new { title = "Feldgleichungen", url = "https://example.org/field", thumbnailUrl = "https://example.org/cover.png" } } }) }), parsedUrls, parsedTitles);
        CollectSourceUrls(JsonSerializer.Serialize(new { url = "https://example.org/field" }), parsedUrls, parsedTitles);
        if (parsedUrls.Count != 1 || parsedTitles["https://example.org/field"] != "Feldgleichungen")
            throw new InvalidOperationException("Source metadata must preserve webpage titles and exclude thumbnail URLs.");
        var redirected = ResolveSourceTitles([
            new("fetch", "Webseite", ["https://example.org/final", "https://example.org/field"], now),
            new("search", "Websuche", ["https://example.org/field"], now.AddSeconds(-1), PageTitles: parsedTitles)
        ], []);
        if (SourcePageTitle(redirected[0], "https://example.org/final") != "Feldgleichungen")
            throw new InvalidOperationException("A webpage fetch must retain a title discovered by the same session's search.");
        var inspectorVisibility = Inspector.Visibility;
        Inspector.Visibility = Microsoft.UI.Xaml.Visibility.Visible; UpdateLayout();
        await SaveMathPreviewAsync(Inspector, "native-outputs-preview.png");
        await SaveMathPreviewAsync(LayoutRoot, "native-colored-chrome-preview.png");
        Inspector.Visibility = inspectorVisibility;
        for (var iteration = 0; iteration < 4; iteration++)
        {
            if (new ButtonAutomationPeer(SourcesSummaryButton).GetPattern(PatternInterface.Invoke) is not IInvokeProvider openSources)
                throw new InvalidOperationException("The source summary is not a keyboard-accessible native button.");
            openSources.Invoke(); UpdateLayout(); await Task.Delay(30);
            if (_sourcesHost.Visibility != Microsoft.UI.Xaml.Visibility.Visible
                || _sourcesHost.Content is not ScrollViewer { Content: StackPanel sourceBody }
                || sourceBody.Children.OfType<StackPanel>().Count() != _sessionSources[owner].Length
                || !sourceBody.Children.OfType<StackPanel>().Select(group => group.Children.OfType<TextBlock>().Single().Text)
                    .SequenceEqual(_sessionSources[owner].Select(action => action.Title)))
                throw new InvalidOperationException("The source summary must open the complete ordered source history: "
                    + JsonSerializer.Serialize(new { iteration, owner, currentSession = _session, activeSourcesSession = _activeSourcesSession,
                        visibility = _sourcesHost.Visibility.ToString(), contentType = _sourcesHost.Content?.GetType().Name,
                        expected = _sessionSources[owner].Select(action => action.Title),
                        actual = (_sourcesHost.Content as ScrollViewer)?.Content is StackPanel diagnosticBody
                            ? diagnosticBody.Children.OfType<StackPanel>().Select(group => group.Children.OfType<TextBlock>().FirstOrDefault()?.Text).ToArray() : [] }));
            ShowChatView(); UpdateLayout(); await Task.Delay(30);
            AssertChatCursorAbsent(ConversationContent);
            if (_messages.Values.All(message => S(message, "status") != "streaming")
                || _messageBlocks.Values.Any(blocks => blocks.Values.Select(BlockContent).OfType<Missum.App.Controls.NativeStreamingMarkdown>()
                    .Any(markdown => markdown.Children.Count == 0)))
                throw new InvalidOperationException("Tab navigation lost the active run or introduced an empty streaming placeholder.");
        }
        ApplyEvent("state.snapshot", original);
        if (_activeSourcesSession is not null || _sourcesHost.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed || _sourcesTabContainer?.Parent == SessionTabsPanel)
            throw new InvalidOperationException("Sources leaked across sessions.");
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-sources-summary-validation.json"),
            JsonSerializer.Serialize(new { passed = true, compactSummaryOnly = true, uniqueUrlAndAttachmentCount = true,
                primaryTextCount = true, webSearchGlobeAndColor = true, sourcesAfterChangesBeforeSubagents = true,
                noIndividualSourcePreviews = true, noAllSourcesCaption = true, keyboardClickOpensSources = true,
                completeHistoryPreserved = true, sessionIsolated = true, repeatedTabNavigation = 4 }), _lifetime.Token);
    }

    private static void VerifyIconBrush(Microsoft.UI.Xaml.Media.Brush brush, string key)
    {
        if (brush is not Microsoft.UI.Xaml.Media.SolidColorBrush colorBrush
            || colorBrush.Color != Missum.App.Controls.NativeIconPalette.ColorFor(key))
            throw new InvalidOperationException("A native functional icon lost its shared semantic color: " + key);
    }

    private async Task VerifyToolIconColorsSmokeAsync()
    {
        var preview = new StackPanel { Spacing = 6, Padding = new Microsoft.UI.Xaml.Thickness(16), MaxWidth = 740,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 25, 25, 25)) };
        MessagesPanel.Children.Add(preview);
        try
        {
            foreach (var (tool, key) in new[] {
                ("web.search", "web"), ("coding.read", "code"), ("coding.updatePlan", "plan"),
                ("research.code.execute", "code"), ("research.deep", "research"), ("math.formalProof", "lean"),
                ("math.smt", "code"), ("assistant.reasoning", "research"), ("assistant.progress", "research"),
                ("document.create", "document"), ("image.generate", "image"), ("speech.synthesize", "speech"),
                ("extension.custom", "tool") })
            {
                var step = new ToolStepView(); preview.Children.Add(step);
                foreach (var status in new[] { "running", "completed" })
                foreach (var expanded in new[] { false, true })
                {
                    step.Update(JsonSerializer.SerializeToElement(new { tool, status, detail = "Lesbarer Werkzeugschritt" }));
                    step.SetExpanded(expanded);
                    // Button templates may not be loaded while an offscreen step
                    // is being prepared; inspect its actual content icon directly.
                    var icon = step.HeaderIcon;
                    var expected = ToolGlyphColor(key, tool);
                    // Tool families carry their own hue; the general role follows the accent, which may be neutral.
                    var general = NativeIconPalette.RoleFor(key, tool) == "controls";
                    if (icon.Foreground is not Microsoft.UI.Xaml.Media.SolidColorBrush brush || brush.Color != expected
                        || brush.Color.A != 255 || !general && Math.Max(brush.Color.R, Math.Max(brush.Color.G, brush.Color.B))
                            - Math.Min(brush.Color.R, Math.Min(brush.Color.G, brush.Color.B)) < 30)
                        throw new InvalidOperationException("A tool-step icon lost its menu color during status or disclosure changes: " + tool);
                }
                step.SetExpanded(false);
            }
            await SaveMathPreviewAsync(preview, "native-tool-icons-preview.png");
        }
        finally { MessagesPanel.Children.Remove(preview); }
    }

    private async Task VerifyChangesReviewSmokeAsync()
    {
        var original = _snapshot.Clone();
        var originalSummary = _currentChangesSummary.ValueKind == JsonValueKind.Object ? _currentChangesSummary.Clone() : default;
        var previousReview = _reviewTabs.FirstOrDefault(tab => tab.RunId == _activeReviewRunId);
        var previousSources = _activeSourcesSession;
        var previousResearch = _activeResearchSessionId;
        var owner = Guid.NewGuid(); var message = Guid.NewGuid(); var run = Guid.NewGuid();
        var longLine = "var payload = \"" + new string('x', 320) + "\";";
        var firstDiff = "diff --git a/first.cs b/first.cs\n--- /dev/null\n+++ b/first.cs\n@@ -0,0 +1,81 @@\n+" + longLine + "\n"
            + string.Join("\n", Enumerable.Range(1, 80).Select(index => $"+var value{index} = {index};"));
        var summary = JsonSerializer.SerializeToElement(new { sessionId = owner, messageId = message, runId = run, revision = 1,
            workspacePath = "C:\\Missum-Smoke", files = new[]
            {
                new { path = "first.cs", addedLines = 81, removedLines = 0, isBinary = false, diff = firstDiff },
                new { path = "second.cs", addedLines = 1, removedLines = 0, isBinary = false,
                    diff = "diff --git a/second.cs b/second.cs\n--- /dev/null\n+++ b/second.cs\n@@ -0,0 +1 @@\n+return 42;" },
            } });
        try
        {
            var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
            snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
            snapshot["chatMode"] = JsonSerializer.SerializeToElement("coding");
            snapshot["conversationRevision"] = JsonSerializer.SerializeToElement(1);
            snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = message, sessionId = owner,
                role = "assistant", status = "completed", content = "Die beiden Dateien wurden geändert.",
                createdAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow } });
            snapshot.Remove("changesSummary");
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot)); RenderMessagesNow();
            var chatChildren = MessagesPanel.Children.ToArray();
            RenderChanges(summary); UpdateLayout();
            if (_currentChangesSummary.ValueKind != JsonValueKind.Object || S(_currentChangesSummary, "runId") != run.ToString()
                || !ChangesSummaryButton.IsEnabled || !chatChildren.SequenceEqual(MessagesPanel.Children)
                || Descendants(Inspector).OfType<TextBlock>().Any(text => text.Text.Contains("first.cs", StringComparison.Ordinal)
                    || text.Text.Contains("second.cs", StringComparison.Ordinal)))
                throw new InvalidOperationException("A file receipt must only update the overlay summary, without file lists in chat or outputs.");

            OpenChangesReview(summary); UpdateLayout(); await Task.Delay(30);
            if (Descendants(ReviewChangesPanel).OfType<NativeDiffView>().Any())
                throw new InvalidOperationException("The review overview eagerly materialized source diffs before a file was selected.");
            var reviewTab = _reviewTabs.Single(tab => tab.RunId == run);
            SetReviewFileExpanded(reviewTab, reviewTab.Files["first.cs"], true);
            UpdateLayout(); await Task.Delay(30);
            var diffs = Descendants(ReviewChangesPanel).OfType<NativeDiffView>().ToArray();
            if (diffs.Length != 1 || ReviewScroll.ScrollableWidth > .5 || ReviewScroll.ScrollableHeight <= 0
                || diffs.Any(diff => Descendants(diff).OfType<ScrollViewer>().Any()
                    || diff.ActualWidth > ReviewChangesPanel.ActualWidth + .5))
                throw new InvalidOperationException("The changes tab must show only the selected file with one vertical scroll area and no nested or horizontal diff scrolling.");
            var firstRows = diffs[0].Content as StackPanel
                ?? throw new InvalidOperationException("The review diff is not in its inline layout.");
            var code = firstRows.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<TextBlock>())
                .Where(text => Grid.GetColumn(text) == 3).ToArray();
            if (code.Length != 81 || code.Any(text => text.TextWrapping != Microsoft.UI.Xaml.TextWrapping.Wrap)
                || code[0].ActualHeight <= code[0].LineHeight * 1.5
                || firstRows.Children.OfType<Microsoft.UI.Xaml.Controls.Border>()
                    .Any(row => row.Child is TextBlock { TextWrapping: Microsoft.UI.Xaml.TextWrapping.NoWrap }))
                throw new InvalidOperationException("Long source and metadata lines must wrap without losing line numbers or source rows.");
            await SaveMathPreviewAsync(ReviewScroll, "native-changes-preview.png");
            ReviewScroll.ChangeView(null, ReviewScroll.ScrollableHeight, null, true);
            UpdateLayout(); await Task.Delay(30);
            var second = ReviewChangesPanel.Children.Last() as Microsoft.UI.Xaml.FrameworkElement
                ?? throw new InvalidOperationException("The second changed file is missing.");
            var bottom = second.TransformToVisual(ReviewScroll).TransformPoint(new Windows.Foundation.Point()).Y + second.ActualHeight;
            if (ReviewScroll.VerticalOffset <= 0 || bottom > ReviewScroll.ActualHeight + .5)
                throw new InvalidOperationException("The outer changes scroll area cannot reach the second file.");
            SetReviewFileExpanded(reviewTab, reviewTab.Files["second.cs"], true);
            UpdateLayout(); await Task.Delay(30);
            if (Descendants(ReviewChangesPanel).OfType<NativeDiffView>().Count() != 1
                || reviewTab.Files["first.cs"].IsExpanded || reviewTab.Files["second.cs"].Diff?.RenderedLineCount != 5)
                throw new InvalidOperationException("Switching review files must release the previous diff without losing the new file.");
            var largeDiff = "diff --git a/large.py b/large.py\n--- /dev/null\n+++ b/large.py\n@@ -0,0 +1,82000 @@\n"
                + string.Join("\n", Enumerable.Range(1, 82_000).Select(index => $"+value_{index} = {index}"));
            var large = reviewTab.Files["second.cs"].Diff!;
            large.UpdateDiff(largeDiff);
            var parsedBy = DateTimeOffset.UtcNow.AddSeconds(15);
            while (large.IsPreparing && DateTimeOffset.UtcNow < parsedBy) await Task.Delay(20);
            if (large.IsPreparing || large.PageCount != 274 || large.RenderedLineCount > Missum.Core.Coding.CodingDiffDocument.PageSize)
                throw new InvalidOperationException("An 82,000-line diff must parse asynchronously and materialize only a bounded page.");
            large.ShowPage(large.PageCount - 1);
            UpdateLayout(); await Task.Delay(30);
            if (large.CurrentPage != 273 || large.RenderedLineCount > Missum.Core.Coding.CodingDiffDocument.PageSize
                || !Descendants(large).OfType<TextBlock>().Any(text => text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>()
                    .Any(inline => inline.Text.Contains("value_82000", StringComparison.Ordinal))))
                throw new InvalidOperationException("Diff paging must reach the final source line with its original content and line number.");

        }
        finally
        {
            ShowChatView();
            var fixtureTab = _reviewTabs.FirstOrDefault(tab => tab.RunId == run);
            if (fixtureTab is not null)
            {
                foreach (var card in fixtureTab.Files.Values) card.Diff?.Dispose();
                _reviewTabs.Remove(fixtureTab); SessionTabsPanel.Children.Remove(fixtureTab.Container);
            }
            ApplyEvent("state.snapshot", original); RenderMessagesNow();
            if (originalSummary.ValueKind == JsonValueKind.Object) RenderChanges(originalSummary);
            if (previousReview is not null && previousReview.SessionId == _session) ShowReviewTab(previousReview);
            else if (previousSources == _session) OpenSourcesTab();
            else if (previousResearch == _session) OpenResearchView();
            RenderSessionTabs();
        }

    }

    private static IEnumerable<Microsoft.UI.Xaml.DependencyObject> Descendants(Microsoft.UI.Xaml.DependencyObject root)
    {
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private async Task VerifyScienceViewsSmokeAsync()
    {
        var previousMode = _mode;
        var previousScienceDiagnostics = Environment.GetEnvironmentVariable("MISSUM_SCIENCE_QA_DIAGNOSTICS");
        Environment.SetEnvironmentVariable("MISSUM_SCIENCE_QA_DIAGNOSTICS", "1");
        try
        {
            _mode = "claudescience";
            RenderSessionTabs();
            if (_researchTabButton?.Parent != SessionTabsPanel || _leanTabButton?.Parent != SessionTabsPanel
                || SessionViewLayouts["claudescience"].Length != 3)
                throw new InvalidOperationException("Claude Science must expose chat, publication and Lean as its fixed session views.");
            _activeResearchSessionId = _session;
            ResearchHost.Visibility = Visibility.Visible;
            RenderResearchView();
            var retainedRoot = _scienceRoot ?? throw new InvalidOperationException("Publication view was not created.");
            var scienceState = ResearchState(_session);
            var previousError = scienceState.Error;
            try
            {
                scienceState.Error = "Publikation-Smoke: Darstellung konnte nicht geladen werden.";
                RenderResearchView();
                if (!ReferenceEquals(ResearchHost.Content, retainedRoot)
                    || _scienceNotice is not { IsOpen: true } || _scienceNotice.Message != scienceState.Error)
                    throw new InvalidOperationException("Publication errors must update without replacing the retained PDF host.");
            }
            finally { scienceState.Error = previousError; RenderResearchView(); }
            var fixture = Environment.GetEnvironmentVariable("MISSUM_SCIENCE_PDF_SMOKE_PATH");
            if (!string.IsNullOrWhiteSpace(fixture) && File.Exists(fixture))
            {
                var pdf = GetPublicationView(_session, fixture);
                _scienceBody!.Children.Add(pdf);
                foreach (var pane in _scienceBody.Children.OfType<FrameworkElement>())
                    pane.Visibility = ReferenceEquals(pane, pdf) ? Visibility.Visible : Visibility.Collapsed;
                pdf.SetActive(true);
                await pdf.LoadAsync(fixture).WaitAsync(TimeSpan.FromSeconds(20));
                UpdateLayout(); await Task.Delay(40);
                if (!retainedRoot.Padding.Equals(new Thickness(0)) || pdf.ActualWidth <= 0
                    || Math.Abs(pdf.ActualWidth - _scienceBody.ActualWidth) > 1 || retainedRoot.Children.Count != 2)
                    throw new InvalidOperationException("The PDF viewer must fill the chat viewport without outer headings or buttons.");
                await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-publication-layout-validation.json"),
                    JsonSerializer.Serialize(new { passed = true, processId = Environment.ProcessId, viewportWidth = _scienceBody.ActualWidth,
                        viewerWidth = pdf.ActualWidth, fullWidth = true, headingsHidden = true, externalPdfButtonsRemoved = true,
                        browserViewer = true, pdf.PageCount, pdf.PdfSource }, JsonOptions));
                if (pdf.PageCount == 0 || !pdf.HasCompletedNavigation || !pdf.IsInitialized)
                    throw new InvalidOperationException("The real PDF preview failed to load.");
                await Task.Delay(500);
                await pdf.CapturePreviewAsync(Path.Combine(App.Current.DataDirectory, "native-publication-preview.png"));
                for (var iteration = 0; iteration < 12; iteration++)
                {
                    ResearchHost.Visibility = Visibility.Collapsed; BodyGrid.Visibility = Visibility.Visible;
                    pdf.SetActive(false);
                    UpdateLayout(); await Task.Delay(30);
                    BodyGrid.Visibility = Visibility.Collapsed; ResearchHost.Visibility = Visibility.Visible;
                    pdf.SetActive(true);
                    UpdateLayout(); await Task.Delay(30);
                    if (pdf.Parent != _scienceBody || !pdf.HasCompletedNavigation || pdf.NavigationCount != 1 || pdf.BrowserFaultCount != 0)
                        throw new InvalidOperationException("Tab switching reloaded or faulted the retained PDF viewer.");
                }
                _publicationViews[_session] = pdf;
                await VerifyPublicationRevisionSmokeAsync(fixture);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("MISSUM_SCIENCE_QA_DIAGNOSTICS", previousScienceDiagnostics);
            _mode = previousMode; ShowChatView(); RenderSessionTabs();
        }
        if (_mode != "claudescience" && (_researchTabButton?.Parent == SessionTabsPanel || _leanTabButton?.Parent == SessionTabsPanel))
            throw new InvalidOperationException("Publication or Lean tab leaked into another mode.");
    }

    private async Task VerifyConversationSelectionSmokeAsync()
    {
        var fixture = new StackPanel { Spacing = 18, Padding = new Microsoft.UI.Xaml.Thickness(12), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black) };
        var firstRun = new Microsoft.UI.Xaml.Documents.Run { Text = "Alpha erste Antwort" };
        var first = new TextBlock { IsTextSelectionEnabled = true, FontSize = 16, Inlines = { firstRun } };
        var middle = new RichTextBlock { IsTextSelectionEnabled = true, FontSize = 16 };
        var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Bold { Inlines = { new Microsoft.UI.Xaml.Documents.Run { Text = "Beta formatierter Absatz" } } });
        middle.Blocks.Add(paragraph);
        var code = new TextBlock { Text = "var value = 42;", IsTextSelectionEnabled = true, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono"), FontSize = 16 };
        var lastRun = new Microsoft.UI.Xaml.Documents.Run { Text = "Gamma zweite Antwort" };
        var last = new TextBlock { IsTextSelectionEnabled = true, FontSize = 16, Inlines = { lastRun } };
        fixture.Children.Add(first); fixture.Children.Add(middle); fixture.Children.Add(code); fixture.Children.Add(last);
        MessagesPanel.Children.Add(fixture);
        ConversationScroll.ChangeView(null, ConversationScroll.ScrollableHeight, null, true);
        fixture.UpdateLayout();
        try
        {
            var start = firstRun.ContentStart.Offset + 2;
            var end = lastRun.ContentStart.Offset + 3;
            _conversationSelection!.SelectForSmoke(first, start, last, end);
            var suffix = Missum.App.Controls.NativeConversationSelection.ReadableSuffix([fixture], middle);
            if (suffix != "Beta formatierter Absatz\n\nvar value = 42;\n\nGamma zweite Antwort")
                throw new InvalidOperationException("Read from here must begin at the paragraph start and include following paragraphs: " + suffix);
            var expected = "pha erste Antwort\n\nBeta formatierter Absatz\n\nvar value = 42;\n\nGam";
            if (_conversationSelection.SelectedText != expected)
                throw new InvalidOperationException("Cross-answer selection text differs: " + _conversationSelection.SelectedText);
            if (first.TextHighlighters.Count == 0 || middle.TextHighlighters.Count == 0 || last.TextHighlighters.Count == 0)
                throw new InvalidOperationException("Cross-answer selection is not highlighted in every text container.");
            await SaveMathPreviewAsync(fixture, "native-selection-preview.png");
            _conversationSelection.SelectForSmoke(last, end, first, start);
            if (_conversationSelection.SelectedText != expected)
                throw new InvalidOperationException("Reverse selection has a different reading order.");
            _conversationSelection.Clear();
            if (_conversationSelection.HasSelection || first.TextHighlighters.Count != 0 || middle.TextHighlighters.Count != 0)
                throw new InvalidOperationException("Selection reset left text or highlights behind.");
        }
        finally { _conversationSelection?.Clear(); MessagesPanel.Children.Remove(fixture); }
    }

    private async Task VerifyComposerFooterSmokeAsync()
    {
        var originalWidth = ComposerSurface.Width;
        var originalStatus = ChatStatus;
        var originalSession = _session;
        var originalRunning = _running;
        try
        {
            _running = false;
            ComposerSurface.Width = 600;
            SelectedToolChip.SetTool("Planmodus", "\uEA80", Missum.App.Controls.NativeIconPalette.BrushFor("plan"));
            SelectedToolChip.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
            Composer.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            SelectedToolChip.SetPointerState(false);
            ComposerSurface.UpdateLayout();
            var width = SelectedToolChip.ActualWidth;
            VerifyChipColor(SelectedToolChip, "plan");
            if (width < 50 || SelectedToolChip.ActualHeight != 28 || ComposerChipsScroll.ActualWidth <= 0)
                throw new InvalidOperationException("The footer tool chip has an invalid layout.");
            await SaveMathPreviewAsync(ComposerSurface, "native-composer-preview.png");
            SelectedToolChip.SetPointerState(true);
            await Task.Delay(150);
            ComposerSurface.UpdateLayout();
            if (!SelectedToolChip.IsRemoveAffordanceVisible || SelectedToolChip.ActualWidth != width)
                throw new InvalidOperationException("Hover changed the chip width or did not expose removal.");
            VerifyChipColor(SelectedToolChip, "plan");
            await SaveMathPreviewAsync(ComposerSurface, "native-composer-hover-preview.png");
            SelectedToolChip.SetPointerState(false);
            // The portable smoke window is hidden, so exercise the same focus-state handler directly.
            SelectedToolChip.SetKeyboardFocusState(true);
            if (!SelectedToolChip.IsRemoveAffordanceVisible)
                throw new InvalidOperationException("Keyboard focus did not expose chip removal.");
            Composer.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            SelectedToolChip.SetKeyboardFocusState(false);
            SelectedToolChip.SetTool("Ein sehr langer Werkzeugname für die Platzprüfung", "\uE8A5", Missum.App.Controls.NativeIconPalette.BrushFor("document"));
            VerifyChipColor(SelectedToolChip, "document");
            ComposerSurface.Width = 460;
            ComposerSurface.UpdateLayout();
            if (Grid.GetRow(ComposerChipsScroll) != 0 || ComposerChipsScroll.ActualWidth < 250
                || SelectedToolChip.ActualWidth < 100)
                throw new InvalidOperationException("Footer chips do not get a visible row at narrow widths.");
            var send = SendButton.TransformToVisual(ComposerSurface).TransformPoint(new Windows.Foundation.Point());
            if (send.X + SendButton.ActualWidth > ComposerSurface.ActualWidth)
                throw new InvalidOperationException("Footer chips pushed the send button out of the composer.");
            await SaveMathPreviewAsync(ComposerSurface, "native-composer-narrow-preview.png");
            ChatStatus = "Export wird vorbereitet";
            ChatStatus = "Export abgeschlossen";
            _chatErrors[_session] = "Prüfhinweis"; RefreshChatNotices();
            if (StatusText.Text != "Export abgeschlossen" || !ErrorBar.IsOpen)
                throw new InvalidOperationException("Chat notices did not update in place.");
            _session = Guid.NewGuid(); RefreshChatNotices();
            if (ErrorBar.IsOpen || StatusText.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed)
                throw new InvalidOperationException("Chat notices leaked into another session.");
            _session = originalSession; RefreshChatNotices();
            if (!ErrorBar.IsOpen) throw new InvalidOperationException("The session error was lost on navigation.");
        }
        finally
        {
            _session = originalSession; _running = originalRunning;
            _chatErrors.Remove(_session); ChatStatus = originalStatus;
            ComposerSurface.Width = originalWidth;
            ClearToolSelection();
        }
        static void VerifyChipColor(Missum.App.Controls.NativeComposerToolChip chip, string key) =>
            VerifyIconBrush(((Grid)((Grid)chip.Content).Children[0]).Children.OfType<FontIcon>().Single().Foreground, key);
    }

    private async Task VerifyMathRenderingSmokeAsync(StackPanel body)
    {
        var math = new Missum.App.Controls.NativeStreamingMarkdown("Ein Bruch $\\frac{1}{2}");
        body.Children.Add(math);
        if (math.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Any())
            throw new InvalidOperationException("An unfinished streamed formula was rendered prematurely.");
        math.UpdateText("Ein Bruch $\\frac{1}{2}$ im Satz.");
        await WaitForNativeMathPreparationAsync(math);
        var paragraph = math.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Single();
        var formula = paragraph.TrailingInlines.OfType<Microsoft.UI.Xaml.Documents.InlineUIContainer>()
            .Select(inline => inline.Child).OfType<Missum.App.Controls.NativeFormulaView>().Single();
        AssertChatCursorAbsent(math);
        if (!formula.IsTypeset || math.Children.Count != 1)
            throw new InvalidOperationException("Inline math failed or an extra streaming decoration was rendered: "
                + JsonSerializer.Serialize(new { formula.IsTypeset, formula.IsRendering, formula.IsLoaded,
                    formula.Source, content = formula.Content?.GetType().Name, children = math.Children.Count,
                    tooltip = ToolTipService.GetToolTip(formula)?.ToString() }));
        math.UpdateText("Ein Bruch $\\frac{1}{2}$ im Satz. Weiterer Text");
        await WaitForNativeMathPreparationAsync(math);
        if (!ReferenceEquals(formula, paragraph.TrailingInlines.OfType<Microsoft.UI.Xaml.Documents.InlineUIContainer>().Single().Child))
            throw new InvalidOperationException("A text delta rebuilt an unchanged inline formula.");
        math.UpdateText("```latex\n$\\frac{1}{2}$\n```\n`$x^2$` bleibt Code.");
        await WaitForNativeMathPreparationAsync(math);
        if (math.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Any() || math.Children.OfType<ScrollViewer>().Any())
            throw new InvalidOperationException("Code examples must preserve their literal LaTeX source.");
        foreach (var protectedSource in new[] { "`code\n$x$\n`", "$$\n$x$" })
        {
            math.UpdateText(protectedSource);
            await WaitForNativeMathPreparationAsync(math);
            if (math.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Any() || math.Children.OfType<ScrollViewer>().Any())
                throw new InvalidOperationException("Multiline code and unfinished display formulas must remain literal while streaming.");
        }
        math.UpdateText("**Die Formel $x^2$ gilt**");
        await WaitForNativeMathPreparationAsync(math);
        var boldParagraph = math.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Single();
        if (!boldParagraph.TrailingInlines.OfType<Microsoft.UI.Xaml.Documents.Bold>().Any())
            throw new InvalidOperationException("Mathematics lost the surrounding Markdown emphasis.");
        math.UpdateText("[Wert $x$](https://example.com)");
        await WaitForNativeMathPreparationAsync(math);
        var linkParagraph = math.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Single();
        if (!linkParagraph.TrailingInlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>().Any()
            || !linkParagraph.TrailingInlines.OfType<Microsoft.UI.Xaml.Documents.InlineUIContainer>().Any(inline => inline.Child is Missum.App.Controls.NativeFormulaView { IsTypeset: true }))
            throw new InvalidOperationException("Mathematics lost the surrounding Markdown hyperlink.");
        var unsupported = new Missum.App.Controls.NativeFormulaView("$\\thisCommandDoesNotExist{x}$", false);
        await WaitForNativeMathPreparationAsync(unsupported);
        if (unsupported.IsTypeset || unsupported.Content is not TextBlock { Text: "$\\thisCommandDoesNotExist{x}$" })
            throw new InvalidOperationException("Unsupported formulas must preserve their readable LaTeX source.");
        math.UpdateText("## Mathematische Darstellung\nEin Bruch $\\frac{1}{2}$ und die Wurzel $\\sqrt{x^2+y^2}$ im laufenden Text.\n\n$$\\int_0^\\infty e^{-x}\\,dx=1$$\n\n$$\\begin{aligned}a&=b+c\\\\d&=e-f\\end{aligned}$$\n\n$$A=\\begin{pmatrix}1&2\\\\3&4\\end{pmatrix}$$\n\nFormeln bleiben als LaTeX kopierbar.");
        await WaitForNativeMathPreparationAsync(math);
        if (math.Children.OfType<ScrollViewer>().Count() != 3 || math.Children.OfType<ScrollViewer>().Any(view => view.Content is not Missum.App.Controls.NativeFormulaView { IsTypeset: true }))
            throw new InvalidOperationException("Display formulas, aligned equations or matrices failed in the portable native runtime.");
        math.MaxWidth = 740;
        math.HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left;
        await SaveMathPreviewAsync(math, "native-math-preview.png");
        if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_MATH_INPUT") is { Length: > 0 } liveInput)
        {
            var liveText = await File.ReadAllTextAsync(liveInput);
            math.UpdateText(liveText);
            await WaitForNativeMathPreparationAsync(math);
            var displayCount = Missum.App.Controls.NativeMathSyntax.Split(liveText).Count(segment => segment.IsMath && segment.Display);
            if (displayCount == 0 || math.Children.OfType<ScrollViewer>().Count() != displayCount
                || math.Children.OfType<ScrollViewer>().Any(view => view.Content is not Missum.App.Controls.NativeFormulaView { IsTypeset: true }))
                throw new InvalidOperationException("The real model response could not be typeset in the portable runtime.");
            await SaveMathPreviewAsync(math, "native-math-live-preview.png");
        }
    }

    private async Task VerifyMarkdownTableSmokeAsync(StackPanel body)
    {
        const string source = "## Die wichtigsten Kandidaten und ihre offenen Punkte\n"
            + "Die Planck-Länge $\\ell_P \\approx 1{,}6\\times10^{-35}$ m liegt außerhalb der experimentellen Reichweite.\n\n"
            + "| Theorie | Stärken | Offene Lücken |\n\n|---|---|---|\n\n"
            + "| **Stringtheorie** | Vereinheitlicht alle Kräfte; enthält Gravitation | Keine eindeutige Vorhersage |\n\n"
            + "| **Loop-Quantengravitation** | Diskrete Geometrie | Klassischer Grenzfall und Materiekopplung |";
        var markdown = new Missum.App.Controls.NativeStreamingMarkdown(source) { MaxWidth = 920 };
        body.Children.Add(markdown);
        try
        {
            var table = markdown.RenderedTables.Single();
            if (table.ColumnDefinitions.Count != 3 || table.RowDefinitions.Count != 3 || table.Children.Count != 9)
                throw new InvalidOperationException("The screenshot's loose Markdown table did not render as native rows and columns.");
            var cells = table.Children.ToArray();
            markdown.UpdateText(source + "\n\n| **AdS/CFT** | Exakte Dualität | Übertragung auf de-Sitter-Räume |\n\nFormeln und Text verwenden dieselbe Schriftgröße.");
            await WaitForNativeMathPreparationAsync(markdown);
            if (!ReferenceEquals(table, markdown.RenderedTables.Single()) || table.RowDefinitions.Count != 4
                || cells.Where((cell, index) => !ReferenceEquals(cell, table.Children[index])).Any())
                throw new InvalidOperationException("A streamed table row replaced existing cells or lost its table layout.");
            var formulaParagraph = markdown.Children.OfType<Missum.App.Controls.NativeMathParagraph>().Single();
            var inlineFormula = formulaParagraph.TrailingInlines.OfType<Microsoft.UI.Xaml.Documents.InlineUIContainer>()
                .Select(inline => inline.Child).OfType<Missum.App.Controls.NativeFormulaView>().Single();
            if (!inlineFormula.IsTypeset || inlineFormula.FontSize != formulaParagraph.FontSize)
                throw new InvalidOperationException("Inline formulas and answer text must use the same font size.");
            AssertChatCursorAbsent(markdown);
            await SaveMathPreviewAsync(markdown, "native-table-math-preview.png");
            markdown.Width = 420; markdown.UpdateLayout();
            if (table.ActualWidth > 421 || table.Children.OfType<Microsoft.UI.Xaml.FrameworkElement>().Any(cell => cell.ActualWidth > 421))
                throw new InvalidOperationException("Table columns failed to wrap inside the narrow chat width.");
            await SaveMathPreviewAsync(markdown, "native-table-narrow-preview.png");
        }
        finally { body.Children.Remove(markdown); }
    }

    private async Task VerifyAnswerStreamingSmokeAsync(JsonElement original)
    {
        var session = Guid.NewGuid(); var id = Guid.NewGuid().ToString();
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id, sessionId = session, role = "assistant", content = "",
            status = "streaming", createdAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow } });
        try
        {
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            foreach (var content in new[] { "Die Antwort beginnt bereits", "Die Antwort beginnt bereits während des Laufs.",
                "Die Antwort beginnt bereits während des Laufs. Weitere Textteile erscheinen fortlaufend." })
            {
                ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = id, content, updatedAt = DateTimeOffset.UtcNow }));
                // Do not force a render: verify the production render timer and the live reveal, which
                // trails the model by about half a second and shows a trailing word once the stream pauses.
                bool Visible() => MessageBlock(id, "source:0") is Missum.App.Controls.NativeStreamingMarkdown markdown && markdown.Children.OfType<TextBlock>()
                        .SelectMany(text => text.Inlines).OfType<Microsoft.UI.Xaml.Documents.Run>().Any(run => run.Text == content);
                for (var waited = 0; waited < 2_000 && !Visible(); waited += 20) await Task.Delay(20);
                if (!Visible() || S(_messages[id], "status") != "streaming")
                    throw new InvalidOperationException("Answer text was not visibly rendered before run completion.");
                AssertChatCursorAbsent(MessageBody(_messageViews[id].View));
            }
            var newestContent = MessageContent(_messages[id]);
            ApplyEvent("conversation.snapshot", JsonSerializer.SerializeToElement(new { sessionId = session, messages = snapshot["messages"] }));
            if (MessageContent(_messages[id]) != newestContent)
                throw new InvalidOperationException("Ein verzögerter Snapshot hat bereits sichtbaren Streamingtext zurückgesetzt.");
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            if (MessageContent(_messages[id]) != newestContent)
                throw new InvalidOperationException("Eine verzögerte Zustandsantwort hat neueren Streamingtext zurückgesetzt.");
            ApplyEvent("conversation.messageCommitted", JsonSerializer.SerializeToElement(new { sessionId = session,
                message = snapshot["messages"][0] }));
            if (MessageContent(_messages[id]) != newestContent)
                throw new InvalidOperationException("Eine ältere Commitmeldung hat neueren Streamingtext zurückgesetzt.");
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-chat-streaming-validation.json"),
                JsonSerializer.Serialize(new { renderer = "WinUI3", passed = true, visibleDeltasBeforeCompletion = 3,
                    tableColumns = 3, tableRows = 4, sharedMathFontSize = 16, reasoningDisclosureDefaultCollapsed = true,
                    chatCursorAbsent = true }));
        }
        finally { ApplyEvent("state.snapshot", original); RenderMessagesNow(); }
    }

    private async Task SaveMathPreviewAsync(Microsoft.UI.Xaml.FrameworkElement math, string filename)
    {
        await WaitForNativeMathPreparationAsync(math);
        math.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        Exception? lastFailure = null;
        var captured = false;
        for (var attempt = 0; attempt < 50 && !captured; attempt++)
        {
            LayoutRoot.UpdateLayout();
            math.UpdateLayout();
            if (math.IsLoaded && math.XamlRoot is not null && math.ActualWidth > 0 && math.ActualHeight > 0)
            {
                await WaitForNativePreviewFrameAsync();
                try
                {
                    await bitmap.RenderAsync(math);
                    captured = true;
                }
                catch (ArgumentException exception) { lastFailure = exception; }
            }
            if (!captured) await Task.Delay(20, _lifetime.Token);
        }
        if (!captured)
            throw new InvalidOperationException("Native preview capture failed: " + JsonSerializer.Serialize(new
            {
                filename, type = math.GetType().Name, math.IsLoaded, math.ActualWidth, math.ActualHeight,
                desiredWidth = math.DesiredSize.Width, desiredHeight = math.DesiredSize.Height,
                visibility = math.Visibility.ToString(), owner = math.Parent?.GetType().Name,
                attached = math.XamlRoot is not null, conversation = ConversationViewKey,
            }), lastFailure);
        if (bitmap.PixelWidth < 100 || bitmap.PixelHeight < 60)
            throw new InvalidOperationException($"The native preview {filename} has no visible layout: {bitmap.PixelWidth}x{bitmap.PixelHeight}.");
        var pixels = await bitmap.GetPixelsAsync();
        using var file = File.Create(Path.Combine(App.Current.DataDirectory, filename));
        using var stream = file.AsRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
    }

    private async Task WaitForNativePreviewFrameAsync()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Rendering(object? sender, object args) => ready.TrySetResult();
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Rendering;
        try { await ready.Task.WaitAsync(TimeSpan.FromMilliseconds(100), _lifetime.Token); }
        catch (TimeoutException) { /* RenderAsync still verifies that this target can actually be captured. */ }
        finally { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Rendering; }
    }
}
