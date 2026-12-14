using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    // Folders whose notice the user closed; it returns with the next start of the app.
    private readonly HashSet<string> _dismissedMissingProjects = new(StringComparer.OrdinalIgnoreCase);
    private string _missingProject = "";
    private bool _movingProject;

    /// <summary>
    /// Shows the notice above the prompt field while the project folder of the displayed session is gone (moved,
    /// renamed, deleted, drive not attached). The folder is looked up off the UI thread: a network path may take long.
    /// </summary>
    private void RefreshMissingProjectNotice()
    {
        if (MissingProjectNotice is null) return;
        var session = _session;
        var workspace = S(_snapshot, "workspacePath");
        if (string.IsNullOrWhiteSpace(workspace) || _dismissedMissingProjects.Contains(workspace)) { ShowMissingProject(""); return; }
        _ = Task.Run(() => Directory.Exists(workspace)).ContinueWith(found => DispatcherQueue.TryEnqueue(() =>
        {
            if (session != _session || !string.Equals(S(_snapshot, "workspacePath"), workspace, StringComparison.Ordinal)) return;
            ShowMissingProject(found.Status == TaskStatus.RanToCompletion && !found.Result ? workspace : "");
        }), TaskScheduler.Default);
    }

    private void ShowMissingProject(string workspace)
    {
        _missingProject = workspace;
        MissingProjectNotice.Visibility = workspace.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (workspace.Length == 0) return;
        MissingProjectTitle.Text = NativeText.Get("Projektordner nicht gefunden");
        MissingProjectPath.Text = workspace;
        MissingProjectHint.Text = NativeText.Format(
            "Der Ordner wurde verschoben, umbenannt oder gelöscht. Gib den neuen Ort an: Verlauf und Gedächtnis ziehen mit um.",
            "The folder was moved, renamed or deleted. Name its new place: history and memory move along.");
        ToolTipService.SetToolTip(MissingProjectPath, workspace);
        MissingProjectPick.IsEnabled = !_movingProject;
    }

    private async void OnPickMovedProject(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            if (await picker.PickSingleFolderAsync() is { } folder) await MoveProjectToAsync(folder.Path);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task MoveProjectToAsync(string folder)
    {
        if (_movingProject || _missingProject.Length == 0) return;
        _movingProject = true;
        MissingProjectPick.IsEnabled = false;
        try { await CommandAsync("session.workspaceMove", new { sessionId = _session, workspacePath = folder }); }
        finally { _movingProject = false; MissingProjectPick.IsEnabled = true; RefreshMissingProjectNotice(); }
    }

    private void OnDismissMissingProject(object sender, RoutedEventArgs e)
    {
        if (_missingProject.Length > 0) _dismissedMissingProjects.Add(_missingProject);
        ShowMissingProject("");
    }
}
