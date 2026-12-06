using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Memory page with knowledge the AI recorded: a Lean pitfall of a Science project and an entry
    /// of the ChatGPT room, each with its kind and the actions Bearbeiten and Vergessen (there is no pinning).
    /// </summary>
    private async Task<int> VerifyMemoryNotesPageSmokeAsync()
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Gedächtnis-Smoke erfordert das isolierte Testprofil.");
        var app = App.Current;
        // The project memory is shared across profiles (ASSISTANT_SHARED_DATA_ROOT); the smoke never writes into the real one.
        var shared = Missum.Infrastructure.Memory.ProjectMemoryPathResolver.ResolveSharedDataDirectory();
        var defaultShared = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalAssistant", "Shared"));
        if (string.Equals(Path.TrimEndingDirectorySeparator(shared), Path.TrimEndingDirectorySeparator(defaultShared), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Gedächtnis-Smoke braucht ASSISTANT_SHARED_DATA_ROOT auf einem eigenen Ordner; das echte Projektgedächtnis bleibt unberührt.");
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
        // A rule of the owner in the same project: it belongs to the same project memory as the AI's knowledge.
        const string rule = "In diesem Projekt schreiben wir Formeln in LaTeX.";
        var scope = UserMemoryScopeResolver.Resolve(workspace, null, null);
        await app.GetService<IUserMemoryStore>().SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, rule, "chat",
            UserMemoryStatus.Active, scope.ProjectKey, scope.ProjectId), CancellationToken.None);

        Frame.Navigate(typeof(MemoryPage));
        var page = Frame.Content as MemoryPage ?? throw new InvalidOperationException("Die Gedächtnisseite wurde nicht geöffnet.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        string[] texts = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(200, _lifetime.Token);
            page.UpdateLayout();
            texts = Descendants(page).OfType<TextBlock>().Select(static block => block.Text).ToArray();
            if (texts.Contains(pitfall) && texts.Contains(roomEntry) && texts.Contains(rule)) break;
        }
        if (!texts.Contains(pitfall) || !texts.Contains(roomEntry) || !texts.Contains(rule))
            throw new InvalidOperationException("Die Gedächtnisseite zeigt Regel oder von der KI festgehaltenes Wissen nicht.");
        // A table: column headers, and kind and origin as cells of their own.
        if (!texts.Contains("Eintrag") || !texts.Contains("Art") || !texts.Contains("Herkunft") || !texts.Contains("Festgehalten")
            || !texts.Contains("Fallstrick") || !texts.Contains("Von der KI") || !texts.Contains("Projektregel") || !texts.Contains("Von dir")
            || !texts.Contains("ChatGPT") || texts.Contains("Projektwissen"))
            throw new InvalidOperationException("Das Projektgedächtnis zeigt keine Tabelle mit Art und Herkunft oder den ChatGPT-Bereich nicht (oder noch eine getrennte Karte Projektwissen).");
        // „Bearbeiten“ and „Vergessen“ appear only while a row is hovered.
        var hiddenUntilHover = Descendants(page).OfType<Button>().Where(static button => button.Content as string is "Bearbeiten" or "Vergessen")
            .All(static button => VisualTreeHelper.GetParent(button) is StackPanel { Opacity: 0, IsHitTestVisible: false });
        if (!hiddenUntilHover) throw new InvalidOperationException("Die Aktionen sind ohne Hover sichtbar.");
        // Keyboard users reach them too: focusing a button shows the actions of its row.
        var firstEdit = Descendants(page).OfType<Button>().First(static button => button.Content as string == "Bearbeiten");
        firstEdit.Focus(FocusState.Keyboard);
        await Task.Delay(300, _lifetime.Token);
        if (VisualTreeHelper.GetParent(firstEdit) is not StackPanel { Opacity: 1 })
            throw new InvalidOperationException("Mit Tastaturfokus erscheinen die Aktionen der Zeile nicht.");
        // One system: the owner's rule and the AI's pitfall stand in the same project group, the ChatGPT room in another.
        var together = Descendants(page).OfType<StackPanel>().Any(panel =>
        {
            var inside = Descendants(panel).OfType<TextBlock>().Select(static block => block.Text).ToArray();
            return inside.Contains(pitfall) && inside.Contains(rule) && !inside.Contains(roomEntry);
        });
        if (!together) throw new InvalidOperationException("Projektregel und Projektwissen stehen nicht in einer gemeinsamen Projektgruppe.");
        var actions = Descendants(page).OfType<Button>().Select(static button => button.Content as string).ToArray();
        if (actions.Count(static label => label == "Bearbeiten") < 2 || !actions.Contains("Vergessen")
            || actions.Contains("Anheften") || actions.Contains("Lösen"))
            throw new InvalidOperationException("Einträge im Gedächtnis lassen sich nicht bearbeiten oder vergessen – oder es gibt noch „Anheften“.");
        await SaveMathPreviewAsync(page, "native-memory-notes-page.png");
        await File.WriteAllTextAsync(Path.Combine(app.DataDirectory, "native-memory-notes-validation.json"), JsonSerializer.Serialize(new
        {
            passed = true, projectPitfallShown = true, chatGptRoomShown = true, kindAndOriginShown = true, actionsShown = true, rulesAndKnowledgeTogether = true, tableWithActionsOnHover = true,
        }), _lifetime.Token);
        return 0;
    }
}
