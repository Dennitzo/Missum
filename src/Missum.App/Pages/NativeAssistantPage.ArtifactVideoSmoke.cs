using System.Security.Cryptography;
using System.Text.Json;
using Missum.App.Controls;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Editing;
using Windows.Storage;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// A video in the chat is a small frame in its own shape with a play mark; a click opens the untouched original.
    /// </summary>
    private async Task VerifyArtifactVideoSmokeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Video-Thumbnail-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        var chats = App.Current.GetService<IChatRepository>();
        var artifacts = App.Current.GetService<IChatArtifactRepository>();
        var session = await chats.CreateSessionAsync("Video-Vorschau-Smoke", _lifetime.Token);
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Videovorschau", MessageStatus.Completed, cancellationToken: _lifetime.Token);
        var host = new Grid { Width = 640, HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 32, 32, 32)) };
        try
        {
            var bytes = await CreateVideoSmokeAsync();
            using var input = new MemoryStream(bytes);
            var artifact = await artifacts.ImportAsync(message.Id, "smoke-" + Guid.NewGuid().ToString("N"), "hafen-morgen.mp4", "video/mp4",
                Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, "stable-diffusion.cpp", null, null, input, _lifetime.Token);
            var opened = new List<string>();
            var links = new NativeArtifactLinks([JsonSerializer.SerializeToElement(new { id = artifact.Id, fileName = artifact.FileName,
                contentType = artifact.ContentType, length = artifact.Length, sha256 = artifact.Sha256 })], message.Id)
            {
                OpenFileSmokeAdapter = file => { opened.Add(file.Path); return Task.FromResult(true); },
            };
            host.Children.Add(links);
            MessagesPanel.Children.Add(host);
            await WaitArtifactImageSmokeAsync(() => links.Thumbnails.Single().HasPicture);
            var tile = links.Thumbnails.Single();
            host.UpdateLayout();
            if (!tile.IsVideo || Math.Abs(tile.Button.ActualHeight * 16 / 9 - tile.Button.ActualWidth) > 2
                || !Descendants(tile.Button).OfType<FontIcon>().Any(static icon => icon.Glyph == "\uF5B0" && icon.ActualWidth > 0))
                throw new InvalidOperationException($"Das Video zeigt kein Einzelbild mit Abspielzeichen im eigenen Seitenverhältnis: {tile.Button.ActualWidth} x {tile.Button.ActualHeight}");
            await SaveMathPreviewAsync(host, "native-artifact-video-preview.png");

            var button = Descendants(links).OfType<Button>().Single(item => AutomationProperties.GetAutomationId(item) == "artifact-" + artifact.Id.ToString("N"));
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            await WaitArtifactImageSmokeAsync(() => opened.Count == 1);
            if (Path.GetFileName(opened[0]) != artifact.FileName
                || Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(opened[0], _lifetime.Token))) != artifact.Sha256)
                throw new InvalidOperationException("Ein Klick startet nicht das unveränderte Video.");
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-artifact-video-validation.json"),
                JsonSerializer.Serialize(new { passed = true, tile.Button.ActualWidth, tile.Button.ActualHeight, openedOriginal = true }), _lifetime.Token);
        }
        finally
        {
            MessagesPanel.Children.Remove(host);
            await chats.DeleteSessionAsync(session.Id, CancellationToken.None);
        }
    }

    /// <summary>Two seconds of a 16:9 picture as MP4, made by Windows itself.</summary>
    private async Task<byte[]> CreateVideoSmokeAsync()
    {
        var folder = Directory.CreateDirectory(Path.Combine(App.Current.DataDirectory, "video-smoke")).FullName;
        var source = Path.Combine(folder, "standbild.png");
        await File.WriteAllBytesAsync(source, await EncodePictureSmokeAsync(1280, 720), _lifetime.Token);
        var target = Path.Combine(folder, "clip.mp4");
        await File.WriteAllBytesAsync(target, [], _lifetime.Token);
        var composition = new MediaComposition();
        composition.Clips.Add(await MediaClip.CreateFromImageFileAsync(await StorageFile.GetFileFromPathAsync(source), TimeSpan.FromSeconds(2)));
        var reason = await composition.RenderToFileAsync(await StorageFile.GetFileFromPathAsync(target));
        return reason == Windows.Media.Transcoding.TranscodeFailureReason.None ? await File.ReadAllBytesAsync(target, _lifetime.Token)
            : throw new InvalidOperationException("Windows konnte das Probevideo nicht erzeugen: " + reason);
    }
}
