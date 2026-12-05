using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;

namespace Missum.App.Pages;

/// <summary>
/// The memory as a sub page of the settings. It shows what Missum recorded from chats and runs,
/// grouped for an overview: the profile every mode receives (by kind), each project's own rules,
/// suggestions that are not active yet and the rejected approaches agent runs left in a project.
/// Every entry can be edited or forgotten here; suggestions can be kept or discarded.
/// </summary>
public sealed partial class MemoryPage : Page
{
    private readonly ILogger<MemoryPage> _logger;
    private readonly IUserMemoryStore _store;
    private readonly IChatRepository _chats;
    private readonly UserMemoryService _memory;
    private readonly IProjectMemoryStore _projectMemory;
    private bool _busy;

    /// <summary>Profile groups in display order.</summary>
    private static readonly (UserMemoryKind Kind, string Title)[] ProfileGroups =
    [
        (UserMemoryKind.Fact, "Über dich"),
        (UserMemoryKind.Preference, "Vorlieben"),
        (UserMemoryKind.Instruction, "Dauerhafte Anweisungen"),
        (UserMemoryKind.Correction, "Korrekturen"),
        (UserMemoryKind.ProjectRule, "Weitere Regeln"),
    ];

    public MemoryPage()
    {
        InitializeComponent();
        NativeNotice.Attach(StatusBar);
        _logger = App.Current.GetService<ILogger<MemoryPage>>();
        _store = App.Current.GetService<IUserMemoryStore>();
        _chats = App.Current.GetService<IChatRepository>();
        _memory = App.Current.GetService<UserMemoryService>();
        _projectMemory = App.Current.GetService<IProjectMemoryStore>();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async Task ReloadAsync()
    {
        try
        {
            var overview = await UserMemoryPresentation.LoadAsync(_store, _chats, CancellationToken.None, _projectMemory);
            BuildProfile(overview.Global);
            BuildProjects(overview.Projects);
            BuildKnowledge(overview.Knowledge);
            BuildSuggestions(overview.Suggestions);
            if (UserMemoryService.EnvironmentDisabled)
                ShowStatus($"Das Gedächtnis ist auf diesem PC abgeschaltet ({UserMemoryService.DisabledEnvironmentVariable}); Chats bekommen diese Einträge nicht.",
                    InfoBarSeverity.Warning);
            else if (UserMemoryService.SwitchedOffInSettings)
                ShowStatus("Das Gedächtnis ist in den Einstellungen ausgeschaltet. Die Einträge bleiben erhalten, Chats bekommen sie aber nicht.",
                    InfoBarSeverity.Warning);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLog.SettingsActionFailed(_logger, exception);
            ShowStatus(exception.Message, InfoBarSeverity.Error);
        }
    }

    private void BuildProfile(IReadOnlyList<UserMemoryEntry> entries)
    {
        ProfilePanel.Children.Clear();
        foreach (var (kind, title) in ProfileGroups)
        {
            var group = entries.Where(entry => entry.Kind == kind).OrderByDescending(static entry => entry.UpdatedAt).ToList();
            if (group.Count > 0) ProfilePanel.Children.Add(Group(title, group.Select(entry => EntryItem(entry, withKind: false))));
        }
        if (ProfilePanel.Children.Count == 0)
            ProfilePanel.Children.Add(Empty("Missum hat noch nichts für alle Modi festgehalten. Das geschieht, sobald du in einem Chat etwas Dauerhaftes festlegst, etwa „Antworte mir immer auf Deutsch.“"));
    }

    private void BuildProjects(IReadOnlyList<UserMemoryProjectSection> sections)
    {
        ProjectsPanel.Children.Clear();
        foreach (var section in sections)
        {
            ProjectsPanel.Children.Add(Group(section.Scope.Label ?? section.Scope.ProjectKey ?? "Projekt",
                section.Entries.Select(entry => EntryItem(entry, withKind: true))));
        }
        if (ProjectsPanel.Children.Count == 0)
            ProjectsPanel.Children.Add(Empty("Noch keine projektbezogenen Einträge. Sag in einem Projektchat etwa „In diesem Projekt schreiben wir Tests mit xUnit.“"));
    }

    private void BuildKnowledge(IReadOnlyList<ProjectKnowledgeSection> sections)
    {
        KnowledgePanel.Children.Clear();
        foreach (var section in sections)
        {
            KnowledgePanel.Children.Add(Group(section.Scope.Label ?? section.Scope.ProjectKey ?? "Projekt",
                section.Entries.OrderByDescending(static entry => entry.IsPinned).ThenByDescending(static entry => entry.UpdatedAt)
                    .Select(KnowledgeItem)));
        }
        if (KnowledgePanel.Children.Count == 0)
            KnowledgePanel.Children.Add(Empty("Noch kein Wissen festgehalten. Die KI notiert Fallstricke, verworfene Ansätze, Entscheidungen und geprüfte Ergebnisse selbst, sobald sie sie lernt."));
    }

    private void BuildSuggestions(IReadOnlyList<UserMemorySuggestion> suggestions)
    {
        SuggestionsPanel.Children.Clear();
        foreach (var scope in suggestions.GroupBy(static suggestion => suggestion.ProjectLabel ?? string.Empty)
                     .OrderBy(static group => group.Key.Length == 0 ? 0 : 1).ThenBy(static group => group.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var title = scope.Key.Length == 0 ? "Für alle Modi" : "Projekt " + scope.Key;
            SuggestionsPanel.Children.Add(Group(title, scope.Select(suggestion => SuggestionItem(suggestion.Entry))));
        }
        if (SuggestionsPanel.Children.Count == 0)
            SuggestionsPanel.Children.Add(Empty(NativeText.Get("Keine offenen Vorschläge.")));
    }

    private Border EntryItem(UserMemoryEntry entry, bool withKind) => Item(entry.Content, Meta(entry, withKind),
        Action("Bearbeiten", () => EditAsync(entry)),
        Action("Vergessen", () => ForgetAsync(entry)));

    private Border SuggestionItem(UserMemoryEntry entry)
    {
        // The memory never grants rights; such a suggestion can only be discarded.
        var permission = UserMemoryPermissionGuard.SoundsLikePermission(entry.Content);
        var meta = Meta(entry, withKind: true);
        if (permission) meta += " · klingt nach einer Berechtigung: Das Gedächtnis vergibt keine Rechte, Missum fragt weiterhin nach";
        var keep = Action("Behalten", () => KeepAsync(entry));
        keep.IsEnabled = !permission;
        return Item(entry.Content, meta, keep, Action("Verwerfen", () => ForgetAsync(entry)));
    }

    private Border KnowledgeItem(ProjectMemoryEntry entry)
    {
        var meta = string.Format(CultureInfo.CurrentCulture, "{0} · festgehalten am {1:d}", ProjectMemoryNoteTool.KindLabel(entry.Kind),
            entry.CreatedAt.ToLocalTime().DateTime);
        if (entry.Source.StartsWith("memory.notes", StringComparison.Ordinal)) meta += " · von der KI gepflegt";
        if (entry.IsPinned) meta += " · angeheftet";
        return Item(entry.Content, meta,
            Action("Bearbeiten", () => EditKnowledgeAsync(entry)),
            Action(entry.IsPinned ? "Lösen" : "Anheften", () => PinAsync(entry)),
            Action("Vergessen", () => DeleteKnowledgeAsync(entry)));
    }

    private async Task EditKnowledgeAsync(ProjectMemoryEntry entry)
    {
        var editor = new TextBox
        {
            Text = entry.Content,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            MaxLength = ProjectMemoryNoteTool.MaximumCharacters,
            MinWidth = 420,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Eintrag bearbeiten"),
            Content = editor,
            PrimaryButtonText = NativeText.Get("Speichern"),
            CloseButtonText = NativeText.Get("Abbrechen"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var text = string.Join(' ', editor.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length < 8 || string.Equals(text, entry.Content, StringComparison.Ordinal)) return;
        await RunAsync(() => _projectMemory.UpdateAsync(entry.Id, entry.Version,
            new ProjectMemoryUpdate(entry.Kind, text, "manual", DateTimeOffset.UtcNow), CancellationToken.None),
            "Eintrag gespeichert. Spätere Läufe bekommen die geänderte Fassung.");
    }

    private async Task EditAsync(UserMemoryEntry entry)
    {
        var editor = new TextBox
        {
            Text = entry.Content,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            MaxLength = UserMemoryRecognitionService.MaximumStatementCharacters,
            MinWidth = 420,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Eintrag bearbeiten"),
            Content = editor,
            PrimaryButtonText = NativeText.Get("Speichern"),
            CloseButtonText = NativeText.Get("Abbrechen"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var text = UserMemoryRecognitionService.CleanStatement(editor.Text);
        if (text.Length == 0)
        {
            ShowStatus("Ein Eintrag braucht 8 bis 300 Zeichen.", InfoBarSeverity.Warning);
            return;
        }
        if (string.Equals(text, entry.Content, StringComparison.Ordinal)) return;
        if (UserMemoryPermissionGuard.SoundsLikePermission(text))
        {
            ShowStatus("Das Gedächtnis vergibt keine Rechte: Ein Eintrag, der Rückfragen abschaltet oder Zugriff erteilt, wird nicht gespeichert.", InfoBarSeverity.Warning);
            return;
        }
        await RunAsync(() => _memory.ReviseAsync(entry.Id, entry.Revision, new UserMemoryDraft(
            entry.Kind, entry.Scope, text, "manual", UserMemoryStatus.Active, entry.ProjectKey, entry.ProjectId,
            SessionId: entry.SessionId), CancellationToken.None),
            "Eintrag gespeichert. Neue Chats bekommen die geänderte Fassung.");
    }

    private async Task ForgetAsync(UserMemoryEntry entry)
    {
        if (!await ConfirmAsync("Eintrag vergessen?", "Missum verwendet den Eintrag nicht mehr und lernt ihn auch aus älteren Chats nicht erneut.", "Vergessen")) return;
        await RunAsync(() => _memory.ForgetAsync(entry.Id, entry.Revision, CancellationToken.None), "Eintrag vergessen.");
    }

    private Task KeepAsync(UserMemoryEntry entry) =>
        RunAsync(() => _memory.ConfirmAsync(entry.Id, entry.Revision, CancellationToken.None), "Vorschlag übernommen. Neue Chats bekommen ihn mit.");

    private Task PinAsync(ProjectMemoryEntry entry) =>
        RunAsync(() => _projectMemory.SetPinnedAsync(entry.Id, entry.Version, !entry.IsPinned, CancellationToken.None),
            entry.IsPinned ? "Eintrag gelöst." : "Eintrag angeheftet. Er wird bei neuen Läufen bevorzugt.");

    private async Task DeleteKnowledgeAsync(ProjectMemoryEntry entry)
    {
        if (!await ConfirmAsync("Verworfenen Ansatz vergessen?", "Der Eintrag wird endgültig aus dem Projektwissen gelöscht. Spätere Läufe bekommen ihn nicht mehr.", "Löschen")) return;
        await RunAsync(() => _projectMemory.DeleteAsync(entry.Id, entry.Version, CancellationToken.None), "Eintrag gelöscht.");
    }

    private async Task<bool> ConfirmAsync(string title, string content, string action)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get(title),
            Content = NativeText.Get(content),
            PrimaryButtonText = NativeText.Get(action),
            CloseButtonText = NativeText.Get("Abbrechen"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Runs one change, reports it and reloads; a conflict means the entry changed meanwhile.</summary>
    private async Task RunAsync(Func<Task> change, string success)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            await change();
            await ReloadAsync();
            ShowStatus(success, InfoBarSeverity.Success);
        }
        catch (ProjectMemoryVersionConflictException)
        {
            await ReloadAsync();
            ShowStatus("Der Eintrag wurde zwischenzeitlich geändert. Die Ansicht ist aktualisiert; bitte erneut versuchen.", InfoBarSeverity.Warning);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLog.SettingsActionFailed(_logger, exception);
            ShowStatus(exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(SettingsPage));
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusBar.Message = NativeText.Get(message);
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }

    /// <summary>A titled group: heading with count, then one framed row per item.</summary>
    private static StackPanel Group(string title, IEnumerable<UIElement> items)
    {
        var rows = items.ToList();
        var group = new StackPanel { Spacing = 6 };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock
        {
            Text = rows.Count.ToString(CultureInfo.CurrentCulture),
            Foreground = ThemeBrush("MissumMutedTextBrush"),
        });
        group.Children.Add(heading);
        foreach (var row in rows) group.Children.Add(row);
        return group;
    }

    private static Button Action(string label, Func<Task> action)
    {
        var text = NativeText.Get(label);
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(10, 3, 10, 4),
            MinHeight = 0,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        button.Click += async (_, _) => await action();
        return button;
    }

    private static Border Item(string text, string meta, params Button[] actions)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (meta.Length > 0)
            content.Children.Add(new TextBlock { Text = meta, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush"), TextWrapping = TextWrapping.Wrap });
        if (actions.Length > 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
            foreach (var action in actions) row.Children.Add(action);
            content.Children.Add(row);
        }
        return new Border
        {
            Child = content,
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrush("MissumStrokeBrush"),
            Background = ThemeBrush("MissumLayerBrush"),
        };
    }

    private static TextBlock Empty(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeBrush("MissumMutedTextBrush"),
    };

    /// <summary>"Vorliebe · festgehalten am 12.11.2026 · 3× in Chats bestätigt".</summary>
    internal static string Meta(UserMemoryEntry entry, bool withKind)
    {
        var parts = new List<string>();
        if (withKind) parts.Add(KindLabel(entry.Kind));
        parts.Add(string.Format(CultureInfo.CurrentCulture, "festgehalten am {0:d}", entry.CreatedAt.ToLocalTime().DateTime));
        if (entry.EvidenceCount > 1)
            parts.Add(string.Format(CultureInfo.CurrentCulture, "{0}× in Chats bestätigt", entry.EvidenceCount));
        return string.Join(" · ", parts);
    }

    internal static string KindLabel(UserMemoryKind kind) => kind switch
    {
        UserMemoryKind.Preference => "Vorliebe",
        UserMemoryKind.Instruction => "Anweisung",
        UserMemoryKind.Correction => "Korrektur",
        UserMemoryKind.ProjectRule => "Projektregel",
        UserMemoryKind.Fact => "Fakt",
        _ => kind.ToString(),
    };

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];
}
