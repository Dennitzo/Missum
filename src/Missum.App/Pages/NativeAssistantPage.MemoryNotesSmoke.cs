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
        // What the AI learned for every project, and the state a session left for the next one.
        const string lesson = "Falsch: sqrt(a+b) = sqrt(a)+sqrt(b). Richtig: gilt nur, wenn a oder b null ist (nachgerechnet).";
        const string state = "Satz 3 ist in Lean bewiesen und geprüft; offen bleibt Abschnitt 4 der Publikation.";
        await store.NoteAsync(new(ProjectMemoryLessons.Room, ProjectMemoryKind.Misconception, lesson, "memory.notes · Lauf smoke", DateTimeOffset.UtcNow));
        await store.SetStateAsync(new(project, ProjectMemoryKind.ProjectState, state, ProjectMemoryLessons.StateSource(session.Id), DateTimeOffset.UtcNow));
        // A rule of the owner in the same project: it belongs to the same project memory as the AI's knowledge.
        const string rule = "In diesem Projekt schreiben wir Formeln in LaTeX.";
        var scope = UserMemoryScopeResolver.Resolve(workspace, null, null);
        await app.GetService<IUserMemoryStore>().SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, rule, "chat",
            UserMemoryStatus.Active, scope.ProjectKey, scope.ProjectId), CancellationToken.None);

        // Each memory is a page of its own behind a card of the overview.
        async Task<(MemoryPage Page, string[] Texts)> OpenAsync(string? key, params string[] expected)
        {
            Frame.Navigate(typeof(MemoryPage), key);
            var opened = Frame.Content as MemoryPage ?? throw new InvalidOperationException("Die Gedächtnisseite wurde nicht geöffnet.");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            string[] found = [];
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(200, _lifetime.Token);
                opened.UpdateLayout();
                found = Descendants(opened).OfType<TextBlock>().Select(static block => block.Text).ToArray();
                if (expected.All(text => found.Any(shown => shown.Contains(text, StringComparison.Ordinal)))) return (opened, found);
            }
            throw new InvalidOperationException($"Die Gedächtnisseite „{key ?? "Übersicht"}“ zeigt nicht: {string.Join(" | ", expected.Where(text => !found.Any(shown => shown.Contains(text, StringComparison.Ordinal))))}");
        }
        // The overview: what the AI learned stands apart from the projects.
        var (overview, _) = await OpenAsync(null, "Profil", ProjectMemoryLessons.RoomLabel, "Für alle Projekte", "Projekte", "ChatGPT", "De-Broglie-Bohm");
        await SaveMathPreviewAsync(overview, "native-memory-notes-overview.png");
        // Lessons: the refuted assumption with its kind.
        var (lessons, _) = await OpenAsync(MemoryPage.ProjectPrefix + ProjectMemoryLessons.Room.ProjectKey, ProjectMemoryLessons.RoomLabel, lesson, "Fehlannahme · Von der KI");
        await SaveMathPreviewAsync(lessons, "native-memory-notes-lessons.png");
        await OpenAsync(MemoryPage.ProjectPrefix + UserMemoryService.ChatGptRoom.ProjectKey, roomEntry);
        // The project: the owner's rule, the AI's pitfall and the state of the session in one table.
        var (page, texts) = await OpenAsync(MemoryPage.ProjectPrefix + project.ProjectKey, pitfall, rule, state,
            "Einträge", "Projektstand · Von der KI", "Fallstrick · Von der KI", "Projektregel · Von dir");
        if (texts.Contains(lesson) || texts.Contains(roomEntry) || texts.Contains("Projektwissen"))
            throw new InvalidOperationException("Das Projektgedächtnis zeigt fremde Einträge oder noch eine getrennte Karte Projektwissen.");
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
            passed = true, liquidGlass = App.Current.IsLiquidGlassEnabled, lessonsShown = true, projectStateShown = true, projectPitfallShown = true, chatGptRoomShown = true, kindAndOriginShown = true, actionsShown = true, rulesAndKnowledgeTogether = true, tableWithActionsOnHover = true,
        }), _lifetime.Token);
        return 0;
    }
}
