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
/// grouped for an overview: the profile every mode receives (by kind), one memory per project – the
/// owner's rules, the AI's knowledge and the project's suggestions together – and the suggestions for
/// all modes. Every entry can be edited or forgotten here; suggestions can be kept or discarded.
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
            // Suggestions for a project are shown with their project; this card keeps those for all modes.
            BuildSuggestions(overview.Suggestions.Where(static suggestion => suggestion.ProjectLabel is null).ToList());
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
            if (group.Count > 0) ProfilePanel.Children.Add(Group(title, group.Select(entry => EntryItem(entry, "Von dir"))));
        }
        if (ProfilePanel.Children.Count == 0)
            ProfilePanel.Children.Add(Empty("Missum hat noch nichts für alle Modi festgehalten. Das geschieht, sobald du in einem Chat etwas Dauerhaftes festlegst, etwa „Antworte mir immer auf Deutsch.“"));
    }

    /// <summary>
    /// One memory per project: the owner's rules and the AI's knowledge in one list (newest first),
    /// each marked with where it comes from, and the project's open suggestions at the end.
    /// </summary>
    private void BuildProjects(IReadOnlyList<ProjectMemorySection> sections)
    {
        ProjectsPanel.Children.Clear();
        foreach (var section in sections)
        {
            var items = section.Rules.Select(entry => (entry.UpdatedAt, Row: EntryItem(entry, "Von dir")))
                .Concat(section.Knowledge.Select(entry => (entry.UpdatedAt, Row: KnowledgeItem(entry))))
                .OrderByDescending(static item => item.UpdatedAt)
                .Select(static item => item.Row)
                .Concat(section.Suggestions.Select(SuggestionItem));
            ProjectsPanel.Children.Add(Group(section.Scope.Label ?? section.Scope.ProjectKey ?? "Projekt", items));
        }
        if (ProjectsPanel.Children.Count == 0)
            ProjectsPanel.Children.Add(Empty("Noch nichts für ein Projekt festgehalten. Sag in einem Projektchat etwa „In diesem Projekt schreiben wir Tests mit xUnit.“ – und die KI notiert Fallstricke, verworfene Ansätze, Entscheidungen und geprüfte Ergebnisse selbst, sobald sie sie lernt."));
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

    /// <summary>One table row: the entry, its kind, where it comes from, when it was recorded, and its actions.</summary>
    private sealed record MemoryRow(string Text, string Kind, string Origin, DateTimeOffset Recorded, string? Note, Button[] Actions);

    private MemoryRow EntryItem(UserMemoryEntry entry, string origin) => new(entry.Content, KindLabel(entry.Kind),
        NativeText.Get(origin) + (entry.EvidenceCount > 1 ? " · " + NativeText.Format("{0}× bestätigt", "confirmed {0}×", entry.EvidenceCount) : string.Empty),
        entry.CreatedAt, null,
        [Action("Bearbeiten", () => EditAsync(entry)), Action("Vergessen", () => ForgetAsync(entry))]);

    private MemoryRow SuggestionItem(UserMemoryEntry entry)
    {
        // The memory never grants rights; such a suggestion can only be discarded.
        var permission = UserMemoryPermissionGuard.SoundsLikePermission(entry.Content);
        var keep = Action("Behalten", () => KeepAsync(entry));
        keep.IsEnabled = !permission;
        return new(entry.Content, KindLabel(entry.Kind), NativeText.Get("Vorschlag"), entry.CreatedAt,
            permission ? NativeText.Get("Klingt nach einer Berechtigung: Das Gedächtnis vergibt keine Rechte, Missum fragt weiterhin nach.") : null,
            [keep, Action("Verwerfen", () => ForgetAsync(entry))]);
    }

    private MemoryRow KnowledgeItem(ProjectMemoryEntry entry) => new(entry.Content, ProjectMemoryNoteTool.KindLabel(entry.Kind),
        NativeText.Get("Von der KI"), entry.CreatedAt, null,
        [Action("Bearbeiten", () => EditKnowledgeAsync(entry)), Action("Vergessen", () => DeleteKnowledgeAsync(entry))]);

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

    private async Task DeleteKnowledgeAsync(ProjectMemoryEntry entry)
    {
        if (!await ConfirmAsync("Eintrag vergessen?", "Der Eintrag wird endgültig aus dem Gedächtnis des Projekts gelöscht. Spätere Läufe bekommen ihn nicht mehr.", "Löschen")) return;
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

    // Table columns: entry (takes the remaining width and wraps), kind, origin, date, actions. Every column has a
    // fixed width except the entry, so the header (without buttons) and the rows (with hidden buttons) line up.
    private static readonly GridLength[] TableColumns =
        [new(1, GridUnitType.Star), new(150), new(150), new(110), new(230)];

    /// <summary>A titled table: heading with count, column headers, then one row per entry.</summary>
    private static StackPanel Group(string title, IEnumerable<MemoryRow> entries)
    {
        var rows = entries.ToList();
        var group = new StackPanel { Spacing = 8 };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15 });
        heading.Children.Add(new TextBlock
        {
            Text = rows.Count.ToString(CultureInfo.CurrentCulture),
            Foreground = ThemeBrush("MissumMutedTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        group.Children.Add(heading);

        var table = new StackPanel();
        var header = TableGrid();
        header.Background = ThemeBrush("MissumLayerBrush");
        header.Padding = new Thickness(14, 8, 14, 8);
        string[] titles = ["Eintrag", "Art", "Herkunft", "Festgehalten"];
        for (var column = 0; column < titles.Length; column++)
        {
            var cell = new TextBlock
            {
                Text = NativeText.Get(titles[column]), FontSize = 12, FontWeight = FontWeights.SemiBold,
                Foreground = ThemeBrush("MissumMutedTextBrush"),
            };
            Grid.SetColumn(cell, column);
            header.Children.Add(cell);
        }
        table.Children.Add(header);
        foreach (var row in rows) table.Children.Add(TableRow(row));
        group.Children.Add(new Border
        {
            Child = table,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrush("MissumStrokeBrush"),
        });
        return group;
    }

    private static Grid TableGrid()
    {
        var grid = new Grid { ColumnSpacing = 16 };
        foreach (var width in TableColumns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return grid;
    }

    /// <summary>
    /// One entry: the text wraps in the first column, the small columns stay on one line. The actions keep their
    /// place but are only visible while the row is hovered or one of its buttons has keyboard focus.
    /// </summary>
    private static Grid TableRow(MemoryRow entry)
    {
        var row = TableGrid();
        row.Padding = new Thickness(14, 10, 14, 10);
        row.BorderThickness = new Thickness(0, 1, 0, 0);
        row.BorderBrush = ThemeBrush("MissumStrokeBrush");
        row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, LineHeight = 20 });
        if (entry.Note is { Length: > 0 } note)
            text.Children.Add(new TextBlock { Text = note, FontSize = 12, FontStyle = Windows.UI.Text.FontStyle.Italic, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("MissumMutedTextBrush") });
        row.Children.Add(text);
        var cells = new[] { entry.Kind, entry.Origin, entry.Recorded.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) };
        for (var column = 0; column < cells.Length; column++)
        {
            var cell = new TextBlock
            {
                Text = NativeText.Get(cells[column]), FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(cell, cell.Text);
            Grid.SetColumn(cell, column + 1);
            row.Children.Add(cell);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in entry.Actions) actions.Children.Add(action);
        Grid.SetColumn(actions, TableColumns.Length - 1);
        row.Children.Add(actions);

        var hovered = false;
        void Update()
        {
            var visible = hovered || entry.Actions.Any(static button => button.FocusState == FocusState.Keyboard);
            actions.Opacity = visible ? 1 : 0;
            actions.IsHitTestVisible = visible;
            row.Background = visible ? ThemeBrush("MissumLayerBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        Controls.PointerHover.Track(row, value => { hovered = value; Update(); });
        row.GotFocus += (_, _) => Update();
        row.LostFocus += (_, _) => Update();
        Update();
        return row;
    }

    private static Button Action(string label, Func<Task> action)
    {
        var text = NativeText.Get(label);
        // The look of every button of the settings („Speichern“), compact for the table row.
        var button = new Button
        {
            Content = text,
            Style = (Style)Application.Current.Resources["MissumPrimaryButtonStyle"],
            Padding = new Thickness(12, 4, 12, 5),
            FontSize = 13,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        button.Click += async (_, _) => await action();
        return button;
    }

    private static TextBlock Empty(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeBrush("MissumMutedTextBrush"),
    };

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
