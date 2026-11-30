using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Controls;

namespace Missum.App.Pages;

/// <summary>
/// Claude Science chapter previews: a click on a chapter card in the chat opens that chapter's PDF in its own
/// closable tab with the publication's PDF viewer.
/// </summary>
public sealed partial class NativeAssistantPage
{
    // Each tab owns a browser-based PDF viewer; the oldest one is closed beyond this number.
    private const int MaximumSectionTabs = 4;
    private readonly List<PublicationSectionTab> _sectionTabs = [];
    private PublicationSectionTab? _activeSectionTab;

    private void AttachPublicationSectionTabs() => NativeArtifactLinks.OpenPublicationSection = OpenPublicationSectionTab;

    private void DetachPublicationSectionTabs()
    {
        if (NativeArtifactLinks.OpenPublicationSection == OpenPublicationSectionTab) NativeArtifactLinks.OpenPublicationSection = null;
        HidePublicationSectionTab();
        foreach (var tab in _sectionTabs.ToArray()) RemovePublicationSectionTab(tab);
    }

    private bool OpenPublicationSectionTab(string path, string title)
    {
        if (_disposed || _session == Guid.Empty || _sessionTabNavigationBusy) return false;
        var fullPath = Path.GetFullPath(path);
        var tab = _sectionTabs.FirstOrDefault(item => item.SessionId == _session
            && string.Equals(item.PdfPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (tab is null)
        {
            tab = CreatePublicationSectionTab(_session, fullPath, title);
            _sectionTabs.Add(tab);
            while (_sectionTabs.Count > MaximumSectionTabs) RemovePublicationSectionTab(_sectionTabs[0]);
        }
        ShowPublicationSectionTab(tab);
        return true;
    }

    private PublicationSectionTab CreatePublicationSectionTab(Guid sessionId, string path, string title)
    {
        var label = new TextBlock { FontSize = 13, MaxWidth = 184, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        content.Children.Add(CreateTabIcon("")); content.Children.Add(label);
        var select = TabButton(); select.Content = content; select.Height = 30;
        select.Padding = new Thickness(10, 0, 5, 0);
        var close = TabButton(); close.Content = CreateTabIcon("", 11);
        close.Width = close.Height = 24; close.Margin = new Thickness(0, 0, 3, 0);
        close.VerticalAlignment = VerticalAlignment.Center;
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(select); Grid.SetColumn(close, 1); row.Children.Add(close);
        var tab = new PublicationSectionTab(sessionId, path, title, new Border { Child = row, MaxWidth = 284 }, select, close, label,
            new NativePublicationView());
        select.Click += (_, _) => ShowPublicationSectionTab(tab);
        close.Click += (_, _) => ClosePublicationSectionTab(tab);
        return tab;
    }

    private void ShowPublicationSectionTab(PublicationSectionTab tab)
    {
        if (_disposed || _sessionTabNavigationBusy || tab.SessionId != _session || !_sectionTabs.Contains(tab)) return;
        SaveConversationOffset();
        ShowChatView();
        if (_toolDetailsHost.Parent is null)
        {
            var parent = (Panel)ResearchHost.Parent;
            parent.Children.Add(_toolDetailsHost);
            Grid.SetRow(_toolDetailsHost, Grid.GetRow(ResearchHost));
            Grid.SetColumn(_toolDetailsHost, Grid.GetColumn(ResearchHost));
        }
        _activeSectionTab = tab;
        BodyGrid.Visibility = Visibility.Collapsed;
        _toolDetailsHost.Content = tab.View;
        _toolDetailsHost.Visibility = Visibility.Visible;
        tab.View.SetActive(true);
        _ = LoadPublicationSectionAsync(tab);
        RenderSessionTabs();
    }

    private async Task LoadPublicationSectionAsync(PublicationSectionTab tab)
    {
        try { await tab.View.LoadAsync(tab.PdfPath, "publication-section:" + tab.PdfPath, _lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // The viewer shows its own notice; a vanished cache file is opened again from the card.
        }
    }

    private void HidePublicationSectionTab()
    {
        if (_activeSectionTab is { } tab) tab.View.SetActive(false);
        _activeSectionTab = null;
    }

    private void ClosePublicationSectionTab(PublicationSectionTab tab)
    {
        if (_disposed || _sessionTabNavigationBusy) return;
        if (ReferenceEquals(_activeSectionTab, tab)) ShowChatView();
        RemovePublicationSectionTab(tab);
        RenderSessionTabs();
    }

    private void RemovePublicationSectionTab(PublicationSectionTab tab)
    {
        if (ReferenceEquals(_activeSectionTab, tab)) HidePublicationSectionTab();
        _sectionTabs.Remove(tab);
        SessionTabsPanel.Children.Remove(tab.Container);
        if (ReferenceEquals(_toolDetailsHost.Content, tab.View)) _toolDetailsHost.Content = null;
        tab.View.Dispose();
    }

    private void SyncPublicationSectionTabsSession()
    {
        if (_activeSectionTab is { } tab && tab.SessionId != _session) ShowChatView();
        foreach (var hidden in _sectionTabs.Where(item => item.SessionId != _session))
            SessionTabsPanel.Children.Remove(hidden.Container);
    }

    private int RenderPublicationSectionTabs(int index)
    {
        foreach (var tab in _sectionTabs)
        {
            if (tab.SessionId != _session) { SessionTabsPanel.Children.Remove(tab.Container); continue; }
            var active = ReferenceEquals(_activeSectionTab, tab);
            ApplyTabAppearance(tab.Container, tab.Select, active);
            SetTabCloseForeground(tab.Close);
            SetTabEnabled(tab.Select, !_sessionTabNavigationBusy);
            SetTabEnabled(tab.Close, !_sessionTabNavigationBusy);
            SetTabText(tab.Label, tab.Title);
            SetTabName(tab.Select, "Kapitel-Tab: " + tab.Title);
            SetTabName(tab.Close, "Kapitel-Tab schließen: " + tab.Title);
            SetTabHelp(tab.Select, active ? "Aktuelle Kapitelvorschau" : "Kapitelvorschau öffnen");
            SetTabToolTip(tab.Select, tab.Title);
            SetTabToolTip(tab.Close, "Kapitel-Tab schließen");
            PositionTab(tab.Container, index++);
        }
        return index;
    }

    private sealed class PublicationSectionTab(Guid sessionId, string pdfPath, string title, Border container, Button select,
        Button close, TextBlock label, NativePublicationView view)
    {
        internal Guid SessionId { get; } = sessionId;
        internal string PdfPath { get; } = pdfPath;
        internal string Title { get; } = title;
        internal Border Container { get; } = container;
        internal Button Select { get; } = select;
        internal Button Close { get; } = close;
        internal TextBlock Label { get; } = label;
        internal NativePublicationView View { get; } = view;
    }
}
