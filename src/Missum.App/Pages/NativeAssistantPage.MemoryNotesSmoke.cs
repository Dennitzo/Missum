using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Memory page with knowledge the AI recorded: a Lean pitfall of a Science project and an entry
    /// of the ChatGPT room, each with its kind and the actions Bearbeiten, Anheften and Vergessen.
    /// </summary>
    private async Task<int> VerifyMemoryNotesPageSmokeAsync()
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Gedächtnis-Smoke erfordert das isolierte Testprofil.");
        var app = App.Current;
        var chats = app.GetService<IChatRepository>();
        var memory = app.GetService<UserMemoryService>();
        var store = app.GetService<IProjectMemoryStore>();
        var workspace = Directory.CreateDirectory(Path.Combine(app.DataDirectory, "De-Broglie-Bohm")).FullName;
        var session = await chats.CreateSessionAsync("De-Broglie-Bohm", ChatMode.ClaudeScience);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        session = (await chats.GetSessionAsync(session.Id))!;
        var project = (await memory.KnowledgeScopeAsync(session, CancellationToken.None))!.Value.Scope;
        const string pitfall = "mut ist in Lean reserviert; Variablen in Lean-Dateien anders benennen.";
        const string roomEntry = "Der Nutzer schreibt eine Publikation zur De-Broglie-Bohm-Theorie.";
        await store.NoteAsync(new(project, ProjectMemoryKind.ErrorResolution, pitfall, "memory.notes · Lauf smoke", DateTimeOffset.UtcNow));
        await store.NoteAsync(new(UserMemoryService.ChatGptRoom, ProjectMemoryKind.Verification, roomEntry, "memory.notes · Lauf smoke", DateTimeOffset.UtcNow));

        Frame.Navigate(typeof(MemoryPage));
        var page = Frame.Content as MemoryPage ?? throw new InvalidOperationException("Die Gedächtnisseite wurde nicht geöffnet.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        string[] texts = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(200, _lifetime.Token);
            page.UpdateLayout();
            texts = Descendants(page).OfType<TextBlock>().Select(static block => block.Text).ToArray();
            if (texts.Contains(pitfall) && texts.Contains(roomEntry)) break;
        }
        if (!texts.Contains(pitfall) || !texts.Contains(roomEntry))
            throw new InvalidOperationException("Die Gedächtnisseite zeigt das von der KI festgehaltene Wissen nicht.");
        if (!texts.Any(static text => text.StartsWith("Fallstrick · festgehalten am", StringComparison.Ordinal) && text.Contains("von der KI gepflegt", StringComparison.Ordinal))
            || !texts.Contains("ChatGPT"))
            throw new InvalidOperationException("Projektwissen zeigt Art, Herkunft oder den ChatGPT-Bereich nicht.");
        var actions = Descendants(page).OfType<Button>().Select(static button => button.Content as string).ToArray();
        if (actions.Count(static label => label == "Bearbeiten") < 2 || !actions.Contains("Anheften") || !actions.Contains("Vergessen"))
            throw new InvalidOperationException("Einträge im Projektwissen lassen sich nicht bearbeiten, anheften oder vergessen.");
        await SaveMathPreviewAsync(page, "native-memory-notes-page.png");
        await File.WriteAllTextAsync(Path.Combine(app.DataDirectory, "native-memory-notes-validation.json"), JsonSerializer.Serialize(new
        {
            passed = true, projectPitfallShown = true, chatGptRoomShown = true, kindAndOriginShown = true, actionsShown = true,
        }), _lifetime.Token);
        return 0;
    }
}
