using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Infrastructure.Company;

namespace Missum.App.Pages;

/// <summary>
/// Fixed tab „Einstellungen“ of the mode „Unternehmensführung“: the operating settings the owner chose at the
/// founding (name, purpose, author, legal status, licences, autonomy, website, folder for new projects) plus the
/// limits of the operation, and the owner's approvals of existing projects per mode („Projekte der Firma“). Saving books one owner change in the company record; a change that alters the rules of
/// procedure writes a new version of the Geschäftsordnung.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private static readonly string[] AutonomyLabels =
        ["Stufe 0 · nur beraten", "Stufe 1 · Veröffentlichung nach Freigabe", "Stufe 2 · selbstständig nach Prüfungen"];

    private static readonly string[] AutonomyMeanings =
    [
        "Die Geschäftsführung plant und entscheidet in der Akte. Jede Aufgabe und jede Veröffentlichung wartet auf deine Freigabe im Posteingang; neue Projekte schlägt sie nur vor.",
        "Aufgaben laufen selbstständig in Firmensitzungen der freigegebenen Projekte. Inhalte für die Webseite werden gegengeprüft und erst nach deiner Freigabe veröffentlicht; neue Projekte schlägt sie dir vor.",
        "Wie Stufe 1, aber Inhalte gehen nach grüner Webseitenprüfung und Gegenprüfung ohne Freigabe online, und neue Projekte legt die Firma im Unternehmens-Repository selbst an. Rücknahmen senken die Stufe automatisch.",
    ];

    private static readonly string[] ContentLicenses = ["", "CC0 1.0", "CC BY 4.0", "CC BY-SA 4.0", "Alle Rechte vorbehalten"];
    private static readonly string[] CodeLicenses = ["", "MIT-0", "MIT", "Apache-2.0", "Alle Rechte vorbehalten"];

    /// <summary>Result of the last save, shown once above the settings after the reload.</summary>
    private string? _mgmtSettingsNotice;

    private async Task RenderSettingsAsync(SqliteCompanyLedger ledger, StackPanel body, int generation)
    {
        var firm = await ledger.GetAsync("FIRMA");
        var bound = await CompanyProjects.BoundAsync(ledger, CancellationToken.None);
        var candidates = await CompanyProjects.CandidatesAsync(App.Current.GetService<IChatRepository>(), CancellationToken.None);
        if (generation != _mgmtGeneration || firm is null) return;
        var settings = CompanyService.SettingsOf(firm);

        if (_mgmtSettingsNotice is { } notice)
        {
            body.Children.Add(ManagementHint("Gespeichert", notice));
            _mgmtSettingsNotice = null;
        }

        var panel = new StackPanel { Spacing = 12, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = NativeText.Get("Betriebseinstellungen"), FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Was du bei der Gründung festgelegt hast. Jede Änderung wird als Entscheidung des Inhabers im Journal gebucht; betrifft sie die Geschäftsordnung (Autor, Lizenzen, Autonomie, Webseite), gilt danach eine neue Fassung. Die Geschäftsführung richtet sich ab ihrem nächsten Lauf danach."),
            FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 165), TextWrapping = TextWrapping.Wrap,
        });

        // Company
        panel.Children.Add(SettingsSection("Firma"));
        var name = new TextBox { Header = NativeText.Get("Name"), Text = settings.Name };
        var purpose = new TextBox { Header = NativeText.Get("Zweck der Firma"), Text = settings.Purpose, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, MaxLength = 1200 };
        var author = new TextBox { Header = NativeText.Get("Autor der Inhalte"), Text = settings.Author ?? string.Empty, PlaceholderText = NativeText.Get("leer: Name der Firma + „AI“") };
        var legal = new TextBox { Header = NativeText.Get("Rechtsstatus"), Text = settings.LegalStatus };
        panel.Children.Add(name);
        panel.Children.Add(purpose);
        panel.Children.Add(author);
        panel.Children.Add(legal);

        // Licences and autonomy
        panel.Children.Add(SettingsSection("Lizenzen und Autonomie"));
        var contentLicense = LicenseBox("Lizenz der Inhalte", ContentLicenses, settings.ContentLicense);
        var codeLicense = LicenseBox("Lizenz des Codes", CodeLicenses, settings.CodeLicense);
        var licences = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        licences.Children.Add(contentLicense);
        licences.Children.Add(codeLicense);
        panel.Children.Add(licences);
        var autonomy = new ComboBox { Header = NativeText.Get("Autonomie"), MinWidth = 320 };
        foreach (var label in AutonomyLabels) autonomy.Items.Add(NativeText.Get(label));
        autonomy.SelectedIndex = Math.Clamp(settings.Autonomy, 0, 2);
        var meaning = new TextBlock { FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 165), TextWrapping = TextWrapping.Wrap, Text = NativeText.Get(AutonomyMeanings[autonomy.SelectedIndex]) };
        autonomy.SelectionChanged += (_, _) => meaning.Text = NativeText.Get(AutonomyMeanings[Math.Clamp(autonomy.SelectedIndex, 0, 2)]);
        panel.Children.Add(autonomy);
        panel.Children.Add(meaning);

        // Website and new projects
        panel.Children.Add(SettingsSection("Webseite und neue Projekte"));
        var website = new ComboBox { Header = NativeText.Get("Webseite (freigegebenes Codex-Projekt)"), MinWidth = 520 };
        website.Items.Add(string.Empty);
        foreach (var path in bound.Where(static project => project.Text("modus") == "codex").Select(static project => project.Text("pfad")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            website.Items.Add(path);
        if (settings.Website is { } current && !website.Items.Contains(current)) website.Items.Add(current);
        website.SelectedItem = settings.Website ?? string.Empty;
        panel.Children.Add(website);
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Veröffentlicht wird nur auf Webseiten mit Generator (tools/build-site.mjs und tools/check-site.mjs) in einem Codex-Projekt mit vollen Rechten."),
            FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 165), TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Neue Projekte der Firma (ab Stufe 2 selbst, sonst nach deiner Zustimmung) entstehen im Unternehmens-Repository unter „ChatGPT“, „Codex“ oder „Claude Science“ im Ordner mit dem Projektnamen: mit vollen Rechten, ohne Commits.")
                + "\n" + (CompanyDirectory.ReadDescriptor(ledger.DirectoryPath)?.Headquarters ?? string.Empty),
            FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 165), TextWrapping = TextWrapping.Wrap,
        });

        // Limits
        panel.Children.Add(SettingsSection("Grenzen des Betriebs"));
        var limits = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        limits.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        limits.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        limits.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        limits.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var initiatives = LimitBox("Selbst initiierte Vorhaben gleichzeitig", settings.MaxOwnInitiatives, 0, 20);
        var modules = LimitBox("Module je Ansicht", settings.MaxModulesPerView, 1, 40);
        var publications = LimitBox("Veröffentlichungen je Woche", settings.PublicationsPerWeek, 0, 500);
        var deadMan = LimitBox("Tage ohne Reaktion bis zum Pflegebetrieb", settings.DeadMansDays, 1, 365);
        Grid.SetColumn(modules, 1);
        Grid.SetRow(publications, 1);
        Grid.SetRow(deadMan, 1);
        Grid.SetColumn(deadMan, 1);
        limits.Children.Add(initiatives);
        limits.Children.Add(modules);
        limits.Children.Add(publications);
        limits.Children.Add(deadMan);
        panel.Children.Add(limits);

        var save = new Button { Content = NativeText.Get("Einstellungen speichern"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 6, 0, 0) };
        save.Click += async (_, _) => await ManagementActionAsync(async () =>
        {
            static string? Choice(ComboBox box) => ((box.IsEditable ? box.Text : null) ?? box.SelectedItem as string)?.Trim() is { Length: > 0 } value ? value : null;
            static int Whole(NumberBox box, int fallback) => double.IsNaN(box.Value) ? fallback : (int)Math.Round(box.Value);
            var requested = new CompanySettings(name.Text, purpose.Text, author.Text, legal.Text, Choice(contentLicense), Choice(codeLicense), autonomy.SelectedIndex, Choice(website),
                Whole(initiatives, settings.MaxOwnInitiatives), Whole(modules, settings.MaxModulesPerView), Whole(publications, settings.PublicationsPerWeek), Whole(deadMan, settings.DeadMansDays));
            save.IsEnabled = false;
            try
            {
                var changed = await Task.Run(() => Companies.UpdateSettingsAsync(ledger, requested));
                _mgmtSettingsNotice = changed.Count == 0 ? NativeText.Get("Keine Änderungen.") : NativeText.Get("Geändert: ") + string.Join(", ", changed) + ".";
            }
            finally
            {
                save.IsEnabled = true;
            }
            await ReloadManagementAsync();
        });
        panel.Children.Add(save);
        body.Children.Add(ManagementCard(panel));

        body.Children.Add(ProjectsCard(ledger, bound, candidates));
        body.Children.Add(ManagementCard(new TextBlock
        {
            Text = NativeText.Get("Firmenakte: ") + ledger.DirectoryPath + "\n" + NativeText.Get("Exporte: ") + CompanyExporter.ExportFolder(ledger),
            FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 150), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
        }));
    }

    /// <summary>
    /// „Projekte der Firma“: the owner's existing projects per mode, each approvable with rights and commit permission.
    /// Approved projects the sidebar no longer lists (no session left, or created by the company) stay in the list.
    /// </summary>
    private Border ProjectsCard(SqliteCompanyLedger ledger, IReadOnlyList<CompanyObject> bound, IReadOnlyList<CompanyProjectCandidate> candidates)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = NativeText.Get("Projekte der Firma"), FontSize = 15, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Freigegebene Projekte sind die Bereiche der Firma. Alle Aufträge eines Projekts laufen dort in seiner einen Firmensitzung „Firma · Projekt“, die du im Projekt jederzeit öffnen kannst. Deine eigenen Sitzungen bleiben für die Firma unsichtbar. Meetings und das Missum-Repository sind nur lesbar; Commits sind aus, bis du sie je Projekt erlaubst."),
            FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 165), TextWrapping = TextWrapping.Wrap,
        });

        var entries = candidates.ToList();
        foreach (var project in bound)
        {
            if (project.Text("pfad") is not { } path || project.Text("modus") is not { } mode) continue;
            if (!entries.Any(item => item.Mode == mode && string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
                entries.Add(new CompanyProjectCandidate(mode, project.Title, path));
        }

        var rows = new List<(CompanyProjectCandidate Project, CheckBox Approved, ComboBox Rights, CheckBox Commit)>();
        foreach (var mode in CompanyKinds.ProjectModes)
        {
            panel.Children.Add(SettingsSection(CompanyProjects.ModeTitle(mode)));
            var ofMode = entries.Where(item => item.Mode == mode).OrderBy(static item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (ofMode.Count == 0)
                panel.Children.Add(new TextBlock { Text = NativeText.Get("Keine Projekte mit Ordner."), FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) });
            foreach (var project in ofMode)
            {
                var existing = bound.FirstOrDefault(item => item.Text("modus") == mode && string.Equals(item.Text("pfad"), project.Path, StringComparison.OrdinalIgnoreCase));
                var locked = CompanyProjects.IsReadOnlyMode(mode) || CompanyPolicy.IsUnder(project.Path, SelfImprovementTool.Repository);
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new StackPanel();
                label.Children.Add(new TextBlock { Text = project.Name, FontSize = 13.5, TextWrapping = TextWrapping.Wrap });
                label.Children.Add(new TextBlock { Text = project.Path, FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150), TextWrapping = TextWrapping.Wrap });
                var approved = new CheckBox { Content = label, IsChecked = existing is not null, MinWidth = 0 };
                var rights = new ComboBox { MinWidth = 110, IsEnabled = !locked, VerticalAlignment = VerticalAlignment.Center };
                rights.Items.Add("lesen");
                rights.Items.Add("voll");
                rights.SelectedItem = locked ? "lesen" : existing?.Text("rechte") ?? "voll";
                var commitAllowed = !locked && mode is "codex" or "science";
                var commit = new CheckBox { Content = NativeText.Get("Commits"), IsChecked = commitAllowed && existing?.Flag("commit") == true, IsEnabled = commitAllowed && (string)rights.SelectedItem == "voll", VerticalAlignment = VerticalAlignment.Center };
                rights.SelectionChanged += (_, _) =>
                {
                    commit.IsEnabled = commitAllowed && (string)rights.SelectedItem == "voll";
                    if (!commit.IsEnabled) commit.IsChecked = false;
                };
                if (!commitAllowed) commit.Visibility = Visibility.Collapsed;
                Grid.SetColumn(rights, 1);
                Grid.SetColumn(commit, 2);
                row.Children.Add(approved);
                row.Children.Add(rights);
                row.Children.Add(commit);
                panel.Children.Add(row);
                rows.Add((project, approved, rights, commit));
            }
        }

        var save = new Button { Content = NativeText.Get("Freigaben speichern"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 6, 0, 0) };
        save.Click += async (_, _) => await ManagementActionAsync(async () =>
        {
            var bindings = rows.Where(static row => row.Approved.IsChecked == true)
                .Select(static row => new CompanyProjectBinding(row.Project.Mode, row.Project.Path, row.Project.Name, (string)row.Rights.SelectedItem, row.Commit.IsChecked == true))
                .ToList();
            save.IsEnabled = false;
            try
            {
                var changed = await Task.Run(() => Companies.SetProjectBindingsAsync(ledger, bindings));
                var sessions = await Task.Run(() => CompanyOperations.EnsureProjectSessionsAsync(ledger));
                if (sessions > 0) changed = [.. changed, sessions.ToString(System.Globalization.CultureInfo.InvariantCulture) + " Firmensitzung(en) angelegt"];
                _mgmtSettingsNotice = changed.Count == 0 ? NativeText.Get("Keine Änderungen.") : NativeText.Get("Projekte: ") + string.Join(", ", changed) + ".";
            }
            finally
            {
                save.IsEnabled = true;
            }
            await ReloadManagementAsync();
        });
        panel.Children.Add(save);
        return ManagementCard(panel);
    }

    private static TextBlock SettingsSection(string title) => new()
    {
        Text = NativeText.Get(title), FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0),
        Foreground = ThemeBrush("MissumTextBrush", 225),
    };

    private static ComboBox LicenseBox(string header, IEnumerable<string> options, string? value)
    {
        var box = new ComboBox { Header = NativeText.Get(header), IsEditable = true, MinWidth = 220 };
        foreach (var option in options) box.Items.Add(option);
        if (value is not null && !box.Items.Contains(value)) box.Items.Add(value);
        box.SelectedItem = value ?? string.Empty;
        box.Text = value ?? string.Empty;
        return box;
    }

    private static NumberBox LimitBox(string header, int value, int minimum, int maximum) => new()
    {
        Header = NativeText.Get(header), Value = value, Minimum = minimum, Maximum = maximum, SmallChange = 1, LargeChange = 5,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
    };
}
