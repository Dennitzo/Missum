using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>Shared helpers of the UI smokes: logical window sizes and a capture of the whole Missum window.</summary>
public sealed partial class NativeAssistantPage
{
    private Windows.Graphics.SizeInt32 SmokeWindowSize(int width, int height)
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        return new((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    /// <summary>Window capture with PrintWindow, so WebView content (Meetings, Browser) is part of the picture.</summary>
    private async Task<object> CaptureWindowAsync(string fileName)
    {
        LayoutRoot.UpdateLayout();
        await Task.Delay(250);
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow);
        var screenshots = new DesktopScreenshotService(NullLogger<DesktopScreenshotService>.Instance);
        var target = screenshots.ListTargets().FirstOrDefault(item => item.Id == "window-" + handle.ToString("X", CultureInfo.InvariantCulture));
        if (target is null) return await CaptureMeetingsAsync(fileName);
        var shot = await screenshots.CaptureAsync(target, CancellationToken.None);
        var path = Path.Combine(App.Current.DataDirectory, fileName);
        await File.WriteAllBytesAsync(path, shot.Content);
        return new { path, shot.Width, shot.Height };
    }
}
