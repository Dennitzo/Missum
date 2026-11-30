using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Coding;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_SECTIONTAB=1: renders one chapter of a small publication with the real chapter renderer,
/// posts it as a card under a coding.edit step and opens it in its own tab, then closes the tab again.
/// Writes sectiontab-*.png and native-sectiontab-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task VerifySectionTabSmokeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Kapitel-Tab-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var report = new Dictionary<string, object?>();
        var checks = new Dictionary<string, object?>();

        // A real chapter render: numbering from the whole manuscript, only the chapter typeset.
        var project = Path.Combine(App.Current.DataDirectory, "SectionSmoke");
        Directory.CreateDirectory(project);
        const string manuscript = "# Smoke-Publikation\n\n## Modell\n\n$$\na = 1\n$$\n\n## Ergebnis\n\nText.\n\n$$\nb = 2\n$$\n\n### Neue Herleitung\n\nNeu: $c = 3$.\n\n$$\nc = 3\n$$\n";
        var section = PublicationSections.Parse(manuscript).Single(static item => item.Title == "Neue Herleitung");
        checks["sectionNumber"] = section.Number == "2.1";
        var source = Path.Combine(project, "Publikation.md");
        await File.WriteAllTextAsync(source, PublicationSections.MarkSection(manuscript, section), new UTF8Encoding(false));
        var pdf = Path.Combine(project, "Kapitel.pdf");
        var clock = Stopwatch.StartNew();
        await App.Current.GetService<DocumentPdfExporter>().RenderPublicationSectionAsync(source, pdf, _lifetime.Token);
        report["renderSeconds"] = clock.Elapsed.TotalSeconds;
        checks["rendered"] = File.Exists(pdf) && new FileInfo(pdf).Length > 1024;

        var chats = App.Current.GetService<IChatRepository>();
        var artifacts = App.Current.GetService<IChatArtifactRepository>();
        var session = await chats.CreateSessionAsync("Kapitel-Tab-Smoke", _lifetime.Token);
        const string text = "Ich habe die Herleitung ergänzt.\n\n";
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, text, MessageStatus.Completed, cancellationToken: _lifetime.Token);
        const string stepId = "section-edit";
        var steps = new[] { new AssistantToolStep(stepId, "coding.edit", "completed", "Publikation.md bearbeitet",
            ContentOffset: text.Length, StartedAt: message.CreatedAt, CompletedAt: message.CreatedAt) };
        await chats.UpdateMessageWithToolStepsAsync(message.Id, text, MessageStatus.Completed, steps, cancellationToken: _lifetime.Token);
        var bytes = await File.ReadAllBytesAsync(pdf, _lifetime.Token);
        await using var stream = new MemoryStream(bytes, writable: false);
        var card = await artifacts.ImportAsync(message.Id, "publication-section-smoke", PublicationSectionPreviewService.FileName(section),
            "application/pdf", Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength, PublicationSectionPreviewService.Provider,
            stepId, null, stream, _lifetime.Token);

        var state = _snapshot.Clone().Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        state["activeSessionId"] = JsonSerializer.SerializeToElement(session.Id);
        state["chatMode"] = JsonSerializer.SerializeToElement("claudescience");
        state["isRunning"] = JsonSerializer.SerializeToElement(false);
        state["isAiBusy"] = JsonSerializer.SerializeToElement(false);
        state["messages"] = JsonSerializer.SerializeToElement(new[]
        {
            new { id = message.Id, sessionId = session.Id, role = "assistant", content = text, status = "completed",
                createdAt = message.CreatedAt, updatedAt = DateTimeOffset.UtcNow, toolSteps = steps,
                artifacts = new[] { new { id = card.Id, fileName = card.FileName, contentType = card.ContentType, length = card.Length,
                    sha256 = card.Sha256, stepId = card.StepId } } },
        }, JsonOptions);
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(state));
        RenderMessagesNow(); UpdateLayout();
        await Task.Delay(600);

        var key = message.Id.ToString();
        var links = _messageBlocks.TryGetValue(key, out var blocks) && blocks.TryGetValue("artifacts:step:" + stepId, out var block)
            ? block as NativeArtifactLinks : null;
        var button = links is null ? null : Descendants(links).OfType<Button>()
            .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "artifact-" + card.Id.ToString("N"));
        checks["cardUnderEdit"] = button is not null;
        report["card"] = card.FileName;
        report["chat"] = await CaptureWindowAsync("sectiontab-1-card.png");
        if (button is not null)
        {
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            await WaitForAsync(() => _activeSectionTab is not null, "Der Kapitel-Tab wurde nicht geöffnet");
            await WaitForAsync(() => _activeSectionTab?.View.HasCompletedNavigation == true, "Das Kapitel-PDF wurde nicht geladen");
            await Task.Delay(1200);
            checks["tabOpen"] = _activeSectionTab is { } tab && SessionTabsPanel.Children.Contains(tab.Container)
                && BodyGrid.Visibility == Visibility.Collapsed && ReferenceEquals(_toolDetailsHost.Content, tab.View);
            checks["tabTitle"] = _activeSectionTab?.Title == Path.GetFileNameWithoutExtension(card.FileName);
            report["tab"] = await CaptureWindowAsync("sectiontab-2-tab.png");
            ClosePublicationSectionTab(_activeSectionTab!);
            await Task.Delay(300);
            checks["closedBackToChat"] = _activeSectionTab is null && _sectionTabs.Count == 0 && BodyGrid.Visibility == Visibility.Visible;
        }

        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-sectiontab-validation.json"),
            JsonSerializer.Serialize(report, Missum.App.Services.Meetings.MeetingJson.Indented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Kapitel-Tab-Smoke fehlgeschlagen: " + string.Join(", ", failed));
    }
}
