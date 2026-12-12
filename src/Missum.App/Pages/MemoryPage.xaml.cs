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
/// The memory as a sub page of the settings. The overview shows one card per memory: the profile every mode
/// receives, every project (the owner's rules, the AI's knowledge and the project's suggestions together) and the
/// open suggestions for all modes. A card opens the memory as its own page (navigation parameter = its key) that
/// lists the entries; every entry can be edited or forgotten there, suggestions can be kept or discarded.
/// </summary>
public sealed partial class MemoryPage : Page
{
    internal const string ProfileKey = "profile";
    internal const string SuggestionsKey = "suggestions";
    internal const string ProjectPrefix = "project:";

    private readonly ILogger<MemoryPage> _logger;
    private readonly IUserMemoryStore _store;
    private readonly IChatRepository _chats;
    private readonly UserMemoryService _memory;
    private readonly IProjectMemoryStore _projectMemory;
    private string? _key;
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

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _key = e.Parameter as string is { Length: > 0 } key ? key : null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await ReloadAsync();

    internal static string ProjectKeyOf(ProjectMemorySection section) =>
        ProjectPrefix + (section.Scope.ProjectKey ?? section.Scope.Label ?? string.Empty);

    private static bool IsLessons(ProjectMemorySection section) => section.Scope.ProjectKey == ProjectMemoryLessons.Room.ProjectKey;

    private static string ProjectTitle(ProjectMemorySection section) => section.Scope.Label ?? section.Scope.ProjectKey ?? NativeText.Get("Projekt");

    private async Task ReloadAsync()
    {
        try
        {
            var overview = await UserMemoryPresentation.LoadAsync(_store, _chats, CancellationToken.None, _projectMemory);
            // Suggestions for a project are shown with their project; the suggestions card keeps those for all modes.
            var suggestions = overview.Suggestions.Where(static suggestion => suggestion.ProjectLabel is null).ToList();
            ContentPanel.Children.Clear();
            if (_key is null) BuildOverview(overview, suggestions);
            else BuildMemory(overview, suggestions);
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

    /// <summary>The overview: the profile, one card per project and the open suggestions, each as a card that opens its page.</summary>
    private void BuildOverview(UserMemoryOverview overview, List<UserMemorySuggestion> suggestions)
    {
        ContentPanel.Children.Add(SectionTitle("Profil"));
        ContentPanel.Children.Add(NativeOpenCard.Create("\uE77B", "controls", NativeText.Get("Für alle Modi"),
            CountText(overview.Global.Count, 0), () => Open(ProfileKey)));
        // What the AI learned from its own mistakes holds everywhere, so it stands apart from the projects.
        if (overview.Projects.FirstOrDefault(IsLessons) is { } lessons)
        {
            ContentPanel.Children.Add(SectionTitle(ProjectMemoryLessons.RoomLabel));
            var lessonsKey = ProjectKeyOf(lessons);
            ContentPanel.Children.Add(NativeOpenCard.Create("\uE82F", "plan", NativeText.Get("Für alle Projekte"),
                CountText(lessons.Knowledge.Count, 0), () => Open(lessonsKey)));
        }
        ContentPanel.Children.Add(SectionTitle("Projekte"));
        foreach (var section in overview.Projects.Where(static section => !IsLessons(section)))
        {
            var key = ProjectKeyOf(section);
            ContentPanel.Children.Add(NativeOpenCard.Create("\uE8B7", "project", ProjectTitle(section),
                CountText(section.Rules.Count + section.Knowledge.Count, section.Suggestions.Count), () => Open(key)));
        }
        if (!overview.Projects.Any(static section => !IsLessons(section)))
            ContentPanel.Children.Add(Empty("Noch nichts für ein Projekt festgehalten. Sag in einem Projektchat etwa „In diesem Projekt schreiben wir Tests mit xUnit.“ – und die KI notiert Fallstricke, verworfene Ansätze, Entscheidungen und geprüfte Ergebnisse selbst, sobald sie sie lernt."));
        if (suggestions.Count > 0)
        {
            ContentPanel.Children.Add(SectionTitle("Vorschläge"));
            ContentPanel.Children.Add(NativeOpenCard.Create("\uE82F", "plan", NativeText.Get("Vorschläge für alle Modi"),
                CountText(0, suggestions.Count), () => Open(SuggestionsKey)));
        }
    }

    /// <summary>One memory as its own page: its entries, newest first, each with its actions.</summary>
    private void BuildMemory(UserMemoryOverview overview, List<UserMemorySuggestion> suggestions)
    {
        if (_key == ProfileKey)
        {
            SetHeading("Für alle Modi", "Diese Einträge gelten für neue Chats in jedem Modus.");
            foreach (var (kind, title) in ProfileGroups)
            {
                var group = overview.Global.Where(entry => entry.Kind == kind).OrderByDescending(static entry => entry.UpdatedAt).ToList();
                if (group.Count > 0) ContentPanel.Children.Add(Group(title, group.Select(entry => EntryItem(entry, "Von dir"))));
            }
            if (ContentPanel.Children.Count == 0)
                ContentPanel.Children.Add(Empty("Missum hat noch nichts für alle Modi festgehalten. Das geschieht, sobald du in einem Chat etwas Dauerhaftes festlegst, etwa „Antworte mir immer auf Deutsch.“"));
            return;
        }
        if (_key == SuggestionsKey)
        {
            SetHeading("Vorschläge für alle Modi", "Missum ergänzt einen vorgeschlagenen Eintrag erst, wenn du ihn behältst.");
            if (suggestions.Count > 0) ContentPanel.Children.Add(Group("Vorschläge", suggestions.Select(suggestion => SuggestionItem(suggestion.Entry))));
            else ContentPanel.Children.Add(Empty(NativeText.Get("Keine offenen Vorschläge.")));
            return;
        }
        if (overview.Projects.FirstOrDefault(section => ProjectKeyOf(section) == _key) is not { } project)
        {
            SetHeading("Projekt", null);
            ContentPanel.Children.Add(Empty("Für dieses Projekt ist nichts mehr festgehalten."));
            return;
        }
        if (IsLessons(project))
            SetHeading(ProjectMemoryLessons.RoomLabel, "Korrigierte Denkfehler und widerlegte Annahmen der KI. Sie gelten in jedem Projekt und Modus, damit derselbe Fehler nicht wieder vorkommt.");
        else
            SetHeading(ProjectTitle(project), "Regeln von dir und Wissen der KI für dieses Projekt. Chats und Läufe des Projekts bekommen beides.");
        var entries = project.Rules.Select(entry => (entry.UpdatedAt, Row: EntryItem(entry, "Von dir")))
            .Concat(project.Knowledge.Select(entry => (entry.UpdatedAt, Row: KnowledgeItem(entry))))
            .OrderByDescending(static item => item.UpdatedAt)
            .Select(static item => item.Row)
            .ToList();
        if (entries.Count > 0) ContentPanel.Children.Add(Group("Einträge", entries));
        if (project.Suggestions.Count > 0) ContentPanel.Children.Add(Group("Vorschläge", project.Suggestions.Select(SuggestionItem)));
        if (ContentPanel.Children.Count == 0) ContentPanel.Children.Add(Empty("Für dieses Projekt ist nichts mehr festgehalten."));
    }

    private void Open(string key) => Frame.Navigate(typeof(MemoryPage), key);

    private void SetHeading(string title, string? subtitle)
    {
        PageTitle.Text = NativeText.Get(title);
        PageSubtitle.Text = subtitle is null ? string.Empty : NativeText.Get(subtitle);
        PageSubtitle.Visibility = subtitle is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string CountText(int entries, int suggestions)
    {
        var text = entries == 1 ? NativeText.Get("1 Eintrag") : NativeText.Format("{0} Einträge", "{0} entries", entries);
        if (suggestions > 0)
            text += " · " + (suggestions == 1 ? NativeText.Get("1 Vorschlag") : NativeText.Format("{0} Vorschläge", "{0} suggestions", suggestions));
        return text;
    }

    private static TextBlock SectionTitle(string title) => new()
    {
        Text = NativeText.Get(title),
        Style = (Style)Application.Current.Resources["MissumSectionTitleStyle"],
        Margin = new Thickness(0, 6, 0, 0),
    };

    /// <summary>One list item: the entry, its kind, where it comes from, when it was recorded, and its actions.</summary>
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
            MaxLength = entry.Kind == ProjectMemoryKind.ProjectState ? ProjectMemoryNoteTool.MaximumStateCharacters : ProjectMemoryNoteTool.MaximumCharacters,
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

    /// <summary>A titled list: heading with count, then one item per entry in a rounded frame.</summary>
    private static StackPanel Group(string title, IEnumerable<MemoryRow> entries)
    {
        var rows = entries.ToList();
        var group = new StackPanel { Spacing = 8 };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = NativeText.Get(title), FontWeight = FontWeights.SemiBold, FontSize = 15 });
        heading.Children.Add(new TextBlock
        {
            Text = rows.Count.ToString(CultureInfo.CurrentCulture),
            Foreground = ThemeBrush("MissumMutedTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        group.Children.Add(heading);

        var list = new StackPanel();
        for (var index = 0; index < rows.Count; index++) list.Children.Add(ListItem(rows[index], first: index == 0));
        group.Children.Add(new Border
        {
            Child = list,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrush("MissumStrokeBrush"),
        });
        return group;
    }

    /// <summary>
    /// One entry: its text, below it kind, origin and date in one muted line. The actions keep their place on the
    /// right but are only visible while the item is hovered or one of its buttons has keyboard focus.
    /// </summary>
    private static Grid ListItem(MemoryRow entry, bool first)
    {
        var row = new Grid { ColumnSpacing = 16, Padding = new Thickness(14, 10, 14, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0);
        row.BorderBrush = ThemeBrush("MissumStrokeBrush");
        row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, LineHeight = 20 });
        text.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", NativeText.Get(entry.Kind), entry.Origin, entry.Recorded.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("MissumMutedTextBrush"),
        });
        if (entry.Note is { Length: > 0 } note)
            text.Children.Add(new TextBlock { Text = note, FontSize = 12, FontStyle = Windows.UI.Text.FontStyle.Italic, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("MissumMutedTextBrush") });
        row.Children.Add(text);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in entry.Actions) actions.Children.Add(action);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        var hovered = false;
        void Update()
        {
            var visible = hovered || entry.Actions.Any(static button => button.FocusState == FocusState.Keyboard);
            actions.Opacity = visible ? 1 : 0;
            actions.IsHitTestVisible = visible;
            row.Background = visible ? NativeOpenCard.HoverTint() : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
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
        // The look of every button of the settings („Speichern“), compact for the list item.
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
