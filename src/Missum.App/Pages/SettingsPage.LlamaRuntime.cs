using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>
/// Card „Unsloth llama.cpp“: one button that is also the status – „Jetzt aktualisieren“ when a newer Unsloth build
/// exists (it updates with rollback), „llama.cpp ist aktuell“ (disabled) when the pinned build is the newest.
/// </summary>
public sealed partial class SettingsPage
{
    private bool _llamaUpdating;

    private static LlamaRuntimeUpdateService LlamaRuntime => App.Current.GetService<LlamaRuntimeUpdateService>();

    private async Task RefreshLlamaRuntimeAsync()
    {
        if (_llamaUpdating) return;
        ShowLlamaRuntime(NativeText.Get("Wird geprüft …"), null, busy: true, canUpdate: false);
        var status = await Task.Run(() => LlamaRuntime.GetStatusAsync(CancellationToken.None));
        if (_llamaUpdating) return;
        var installed = status.Installed is null ? NativeText.Get("kein Build festgelegt")
            : status.Installed + (status.InstalledVariant is null ? string.Empty : " · " + status.InstalledVariant) + (status.InstalledIsUnsloth ? string.Empty : NativeText.Get(" (kein Unsloth-Build)"));
        var detail = NativeText.Get("Installiert: ") + installed
            + (status.Latest is null ? string.Empty : NativeText.Get(" · Neueste Unsloth-Version: ") + status.Latest)
            + (status.CheckError is null ? string.Empty : "\n" + status.CheckError);
        // Unknown (offline) still offers the update: the button tries it.
        ShowLlamaRuntime(NativeText.Get(status.UpToDate ? "llama.cpp ist aktuell" : "Jetzt aktualisieren"), detail, busy: false, canUpdate: !status.UpToDate);
    }

    private async void OnUpdateLlamaRuntime(object sender, RoutedEventArgs e)
    {
        if (_llamaUpdating) return;
        _llamaUpdating = true;
        var progress = new Progress<string>(text => ShowLlamaRuntime(NativeText.Get("Wird aktualisiert …"), text, busy: true, canUpdate: false));
        try
        {
            ShowLlamaRuntime(NativeText.Get("Wird aktualisiert …"), NativeText.Get("Update wird vorbereitet …"), busy: true, canUpdate: false);
            var build = await Task.Run(() => LlamaRuntime.UpdateAsync(progress, CancellationToken.None));
            ShowStatus(NativeText.Get("Unsloth llama.cpp ist aktuell: ") + build, InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowStatus(exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _llamaUpdating = false;
            await RefreshLlamaRuntimeAsync();
        }
    }

    /// <summary>Smoke: the card alone on <paramref name="host"/>, without the page's gateway and catalog loading.</summary>
    internal static async Task<(string State, string Detail, bool CanUpdate, FrameworkElement Card)> ShowLlamaRuntimeCardForSmokeAsync(Panel host)
    {
        var page = new SettingsPage();
        page.Loaded -= page.OnLoaded;
        host.Children.Add(page);
        await page.RefreshLlamaRuntimeAsync();
        return ((string)page.LlamaRuntimeUpdateButton.Content, page.LlamaRuntimeDetail.Text, page.LlamaRuntimeUpdateButton.IsEnabled, page.LlamaRuntimeCard);
    }

    /// <summary>The button carries the status text; the ring next to it turns while checking or updating.</summary>
    private void ShowLlamaRuntime(string buttonText, string? detail, bool busy, bool canUpdate)
    {
        LlamaRuntimeUpdateButton.Content = buttonText;
        if (detail is not null) LlamaRuntimeDetail.Text = detail;
        LlamaRuntimeRing.IsActive = busy;
        LlamaRuntimeRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LlamaRuntimeUpdateButton.IsEnabled = canUpdate && !_llamaUpdating;
    }
}
