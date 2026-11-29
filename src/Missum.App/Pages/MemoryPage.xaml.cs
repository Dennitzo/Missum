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
/// The memory as a read-only sub page of the settings. It shows only what Missum itself recorded from
/// chats, grouped for an overview: the profile every mode receives (by kind), each project's own rules
/// and suggestions that are not active yet. Missum keeps
/// these entries itself; the user changes them by telling a chat.
/// </summary>
public sealed partial class MemoryPage : Page
{
    private readonly ILogger<MemoryPage> _logger;
    private readonly IUserMemoryStore _store;
    private readonly IChatRepository _chats;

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
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusBar.IsOpen = false;
            var overview = await UserMemoryPresentation.LoadAsync(_store, _chats, CancellationToken.None);
            BuildProfile(overview.Global);
            BuildProjects(overview.Projects);
            BuildSuggestions(overview.Suggestions);
            if (UserMemoryService.Disabled)
                ShowStatus($"Das Gedächtnis ist auf diesem PC abgeschaltet ({UserMemoryService.DisabledEnvironmentVariable}); Chats bekommen diese Einträge nicht.",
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
            if (group.Count > 0) ProfilePanel.Children.Add(Group(title, group.Select(entry => Item(entry.Content, Meta(entry, withKind: false)))));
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
                section.Entries.Select(entry => Item(entry.Content, Meta(entry, withKind: true)))));
        }
        if (ProjectsPanel.Children.Count == 0)
            ProjectsPanel.Children.Add(Empty("Noch keine projektbezogenen Einträge. Sag in einem Projektchat etwa „In diesem Projekt schreiben wir Tests mit xUnit.“"));
    }

    private void BuildSuggestions(IReadOnlyList<UserMemorySuggestion> suggestions)
    {
        SuggestionsPanel.Children.Clear();
        foreach (var scope in suggestions.GroupBy(static suggestion => suggestion.ProjectLabel ?? string.Empty)
                     .OrderBy(static group => group.Key.Length == 0 ? 0 : 1).ThenBy(static group => group.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var title = scope.Key.Length == 0 ? "Für alle Modi" : "Projekt " + scope.Key;
            SuggestionsPanel.Children.Add(Group(title, scope.Select(suggestion => Item(suggestion.Entry.Content, Meta(suggestion.Entry, withKind: true)))));
        }
        if (SuggestionsPanel.Children.Count == 0)
            SuggestionsPanel.Children.Add(Empty(NativeText.Get("Keine offenen Vorschläge.")));
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(SettingsPage));
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusBar.Message = message;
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

    private static Border Item(string text, string meta)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (meta.Length > 0)
            content.Children.Add(new TextBlock { Text = meta, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush"), TextWrapping = TextWrapping.Wrap });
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
