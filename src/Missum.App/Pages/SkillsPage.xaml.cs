using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Missum.App.Controls;
using Missum.Skills;

namespace Missum.App.Pages;

/// <summary>
/// The skills as a sub page of the settings. The overview shows one card per skill of the central catalog
/// (skills/ in the repository); a card opens the skill as its own page (navigation parameter = its id) with its text
/// and a card for every further file, which opens the file as its own page (parameter = id/path).
/// </summary>
public sealed partial class SkillsPage : Page
{
    private string? _key;

    public SkillsPage()
    {
        InitializeComponent();
        NativeNotice.Attach(StatusBar);
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _key = e.Parameter as string is { Length: > 0 } key ? key : null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ContentPanel.Children.Clear();
        try
        {
            if (_key is null) BuildOverview();
            else if (_key.IndexOf('/', StringComparison.Ordinal) is var separator and > 0) BuildFile(_key[..separator], _key[(separator + 1)..]);
            else BuildSkill(_key);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or FileNotFoundException or InvalidDataException or System.Text.Json.JsonException)
        {
            ShowStatus(exception.Message, InfoBarSeverity.Error);
        }
    }

    private void BuildOverview()
    {
        foreach (var skill in SkillCatalog.All)
        {
            var id = skill.Id;
            ContentPanel.Children.Add(NativeOpenCard.Create("", skill.Icon, skill.Title, Details(skill), () => Open(id)));
        }
    }

    private void BuildSkill(string id)
    {
        var skill = SkillCatalog.Get(id);
        SetHeading(skill.Title, skill.Description);
        ContentPanel.Children.Add(Card(new NativeStreamingMarkdown(SkillCatalog.Body(id).Replace("\r\n", "\n", StringComparison.Ordinal))));
        var files = skill.Files.Where(path => path != skill.Entry).ToList();
        if (files.Count == 0) return;
        ContentPanel.Children.Add(SectionTitle("Dateien"));
        foreach (var path in files)
        {
            var key = id + "/" + path;
            ContentPanel.Children.Add(NativeOpenCard.Create(IsCode(path) ? "" : "", IsCode(path) ? "code" : "document",
                path, FileDetails(path), () => Open(key)));
        }
    }

    private void BuildFile(string id, string path)
    {
        var skill = SkillCatalog.Get(id);
        var text = SkillCatalog.ReadFile(id, path).Replace("\r\n", "\n", StringComparison.Ordinal);
        SetHeading(path, skill.Title + " · " + FileDetails(path));
        if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            ContentPanel.Children.Add(Card(new NativeStreamingMarkdown(SkillCatalog.WithoutFrontMatter(text))));
            return;
        }
        ContentPanel.Children.Add(Card(new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Cascadia Mono"),
            FontSize = 13,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
        }));
    }

    /// <summary>Where the skill comes from and when Missum loads it.</summary>
    private static string Details(MissumSkill skill)
    {
        var loads = skill.WorkflowProfile is not null
            ? NativeText.Get("lädt mit Claude Science")
            : skill.Preload
                ? NativeText.Select("lädt vollständig bei", "loads in full with") + " " + skill.ToolList
                : NativeText.Select("lädt beim ersten Aufruf von", "loads with the first call of") + " " + skill.ToolList;
        var files = skill.Files.Count == 1 ? NativeText.Get("1 Datei") : NativeText.Format("{0} Dateien", "{0} files", skill.Files.Count);
        var parts = new List<string> { skill.Description, loads };
        if (skill.Detect.Count > 0) parts.Add(NativeText.Select("erkennt", "detects") + " " + string.Join(", ", skill.Detect));
        parts.Add(files);
        return string.Join(" · ", parts);
    }

    private static string FileDetails(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".md" => NativeText.Get("Anleitung (Markdown)"),
        ".py" => NativeText.Get("Python-Skript"),
        ".lean" => NativeText.Get("Lean-Beispiel"),
        _ => NativeText.Get("Datei"),
    };

    private static bool IsCode(string path) => Path.GetExtension(path) is ".py" or ".lean";

    private void Open(string key) => Frame.Navigate(typeof(SkillsPage), key);

    private void SetHeading(string title, string subtitle)
    {
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
    }

    private static Border Card(UIElement content) => new()
    {
        Child = content,
        Style = (Style)Application.Current.Resources["MissumCardStyle"],
    };

    private static TextBlock SectionTitle(string title) => new()
    {
        Text = NativeText.Get(title),
        Style = (Style)Application.Current.Resources["MissumSectionTitleStyle"],
        Margin = new Thickness(0, 6, 0, 0),
    };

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
}
