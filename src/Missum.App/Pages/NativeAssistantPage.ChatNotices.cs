using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private readonly Dictionary<Guid, string> _chatErrors = [];
    private bool _refreshingChatNotices;

    /// <summary>Below the conversation only the red error notice of the session appears; there is no status line.</summary>
    private void RefreshChatNotices()
    {
        if (ErrorBar is null) return;
        _refreshingChatNotices = true;
        try
        {
            ErrorBar.Message = NativeText.Get(ActiveSubagent is { } child
                ? S(child.Snapshot, "error") : _chatErrors.GetValueOrDefault(_session, ""));
            ErrorBar.IsOpen = !string.IsNullOrEmpty(ErrorBar.Message);
            if (ErrorBar.IsOpen) WelcomePanel.Visibility = Visibility.Collapsed;
        }
        finally { _refreshingChatNotices = false; }
    }

    private void OnChatErrorClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_refreshingChatNotices && ActiveSubagent is null) _chatErrors.Remove(_session);
    }
}
