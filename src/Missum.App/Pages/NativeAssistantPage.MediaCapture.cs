using Missum.App.Services;
using Missum.Core.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private static DesktopScreenshotService Screenshots => App.Current.GetService<DesktopScreenshotService>();
    private static ScreenClipCaptureService ScreenClips => App.Current.GetService<ScreenClipCaptureService>();
    private static SystemAudioAnalysisCaptureService AudioCapture => App.Current.GetService<SystemAudioAnalysisCaptureService>();

    /// <summary>
    /// „Medien analysieren“ in a session without any media offers once to record something. The tool stays selected without
    /// a recording as well: a file can follow, or the prompt names one of the project.
    /// </summary>
    private async Task OfferMediaCaptureAsync(string actionId, Guid sessionId)
    {
        if (actionId != BuiltInActionIds.MediaAnalysis || await _coordinator.HasMediaAsync(sessionId, _lifetime.Token)
            || _disposed || _session != sessionId) return;
        var choice = new RadioButtons { SelectedIndex = 0 };
        foreach (var name in new[] { "Bildschirmfoto", "Bildschirmvideo", "Systemton" }) choice.Items.Add(NativeText.Get(name));
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Es ist noch kein Bild, Video oder Ton angehängt. Jetzt etwas aufnehmen? Ohne Aufnahme kannst du Dateien anhängen oder im Prompt Dateien des Projekts nennen."),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(choice);
        var result = await new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Medien analysieren"),
            Content = content,
            PrimaryButtonText = NativeText.Get("Aufnehmen"),
            CloseButtonText = NativeText.Get("Ohne Aufnahme"),
            DefaultButton = ContentDialogButton.Primary,
        }.ShowAsync();
        if (result != ContentDialogResult.Primary || _disposed || _session != sessionId) return;
        _ = choice.SelectedIndex switch
        {
            1 => await CaptureVideoForAnalysisAsync(sessionId),
            2 => await CaptureSystemAudioForAnalysisAsync(sessionId),
            _ => await CaptureScreenshotForAnalysisAsync(sessionId),
        };
    }

    private async Task<bool> CaptureScreenshotForAnalysisAsync(Guid sessionId)
    {
        var target = await SelectCaptureTargetAsync(
            "Bild für die Analyse aufnehmen",
            "Wähle ein Fenster, einen Monitor oder den gesamten Desktop. Missum erstellt genau einen lokalen Screenshot und hängt ihn an diese Sitzung an.");
        if (target is null) return false;

        var screenshot = await Screenshots.CaptureAsync(target, _lifetime.Token);
        await using var stream = new MemoryStream(screenshot.Content, writable: false);
        await _coordinator.ImportAttachmentAsync(sessionId, screenshot.FileName, screenshot.ContentType, stream, _lifetime.Token);
        await FinishNativeMediaImportAsync(sessionId);
        return true;
    }

    private async Task<bool> CaptureVideoForAnalysisAsync(Guid sessionId)
    {
        var target = await SelectCaptureTargetAsync(
            "Video für die Analyse aufnehmen",
            "Wähle ein Fenster, einen Monitor oder den gesamten Desktop. Missum nimmt die Quelle lokal mit zwei Bildern pro Sekunde und höchstens 30 Sekunden ohne Ton auf.");
        if (target is null) return false;

        var capture = ScreenClips;
        await capture.StartAsync(sessionId, target, _lifetime.Token);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void Render(ScreenClipSnapshot value) => status.Text = $"{value.Status}\nQuelle: {value.SourceLabel}\nDauer: {value.ElapsedSeconds:00} / {value.MaximumSeconds:00} Sekunden";
        Render(capture.Current);
        EventHandler<ScreenClipSnapshot>? changed = (_, value) => DispatcherQueue.TryEnqueue(() => Render(value));
        capture.Changed += changed;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Bildschirmclip aufnehmen"),
            Content = status,
            PrimaryButtonText = NativeText.Get("Clip übernehmen"),
            CloseButtonText = NativeText.Get("Verwerfen"),
            DefaultButton = ContentDialogButton.Primary,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                await capture.CancelAsync(CancellationToken.None);
                return false;
            }

            var clip = await capture.StopAsync(CancellationToken.None);
            try
            {
                await using var stream = await OpenCapturedMediaAsync(clip.Path, _lifetime.Token);
                await _coordinator.ImportAttachmentAsync(sessionId, clip.FileName, clip.ContentType, stream, _lifetime.Token);
            }
            finally { TryDeleteCapturedMedia(clip.Path); }
            await FinishNativeMediaImportAsync(sessionId);
            return true;
        }
        catch
        {
            await capture.CancelAsync(CancellationToken.None);
            throw;
        }
        finally { capture.Changed -= changed; }
    }

    private async Task<bool> CaptureSystemAudioForAnalysisAsync(Guid sessionId)
    {
        var capture = AudioCapture;
        await capture.StartAsync(sessionId, _lifetime.Token);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void Render(SystemAudioCaptureSnapshot value) => status.Text = $"{value.Status}\nQuelle: {value.SourceLabel}\nDauer: {value.ElapsedSeconds:00} / {value.MaximumSeconds:00} Sekunden";
        Render(capture.Current);
        EventHandler<SystemAudioCaptureSnapshot>? changed = (_, value) => DispatcherQueue.TryEnqueue(() => Render(value));
        capture.Changed += changed;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Systemaudio aufnehmen"),
            Content = status,
            PrimaryButtonText = NativeText.Get("Audio übernehmen"),
            CloseButtonText = NativeText.Get("Verwerfen"),
            DefaultButton = ContentDialogButton.Primary,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                await capture.CancelAsync(CancellationToken.None);
                return false;
            }

            var audio = await capture.StopAsync(CancellationToken.None);
            await using var stream = new MemoryStream(audio.Content, writable: false);
            await _coordinator.ImportAttachmentAsync(sessionId, audio.FileName, audio.ContentType, stream, _lifetime.Token);
            await FinishNativeMediaImportAsync(sessionId);
            return true;
        }
        catch
        {
            await capture.CancelAsync(CancellationToken.None);
            throw;
        }
        finally { capture.Changed -= changed; }
    }

    private async Task<DesktopCaptureTarget?> SelectCaptureTargetAsync(string title, string description)
    {
        var targets = Screenshots.ListTargets();
        if (targets.Count == 0)
            throw new InvalidOperationException("Windows meldet keinen aufnehmbaren Bildschirm und kein aufnehmbares Fenster.");

        var selector = new ComboBox
        {
            Header = NativeText.Get("Aufnahmequelle"),
            ItemsSource = targets,
            DisplayMemberPath = nameof(DesktopCaptureTarget.DisplayName),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(selector);
        var result = await new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = NativeText.Get("Aufnehmen"),
            CloseButtonText = NativeText.Get("Abbrechen"),
            DefaultButton = ContentDialogButton.Primary,
        }.ShowAsync();
        return result == ContentDialogResult.Primary ? selector.SelectedItem as DesktopCaptureTarget : null;
    }

    private async Task FinishNativeMediaImportAsync(Guid sessionId)
    {
        if (_disposed || _session != sessionId) return;
        await SetInspectorVisibleAsync(true);
        await RefreshForExternalActivationAsync();
    }

    private static async Task<FileStream> OpenCapturedMediaAsync(string path, CancellationToken cancellationToken)
    {
        IOException? lastError = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1_048_576,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (IOException exception)
            {
                lastError = exception;
                await Task.Delay(100, cancellationToken);
            }
        }
        throw new IOException("Der fertiggestellte Bildschirmclip konnte nicht für die lokale Speicherung geöffnet werden.", lastError);
    }

    private static void TryDeleteCapturedMedia(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task CancelNativeMediaCaptureAsync()
    {
        try { await ScreenClips.CancelAsync(CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        try { await AudioCapture.CancelAsync(CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }
}
