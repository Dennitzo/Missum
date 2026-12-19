using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    /// <summary>Indented JSON with the declared property names, for the Model Hub smoke reports.</summary>
    private static readonly JsonSerializerOptions LiveReportJson = new() { WriteIndented = true };

    private static async Task WaitForAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure);
            await Task.Delay(100);
        }
    }

    /// <summary>Indented web JSON for smoke reports.</summary>
    private static readonly JsonSerializerOptions SmokeJsonIndented = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    /// <summary>Window capture with PrintWindow, so WebView content (Browser) is part of the picture.</summary>
    private async Task<object> CaptureWindowAsync(string fileName)
    {
        LayoutRoot.UpdateLayout();
        await Task.Delay(250);
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow);
        var screenshots = new DesktopScreenshotService(NullLogger<DesktopScreenshotService>.Instance);
        var target = screenshots.ListTargets().FirstOrDefault(item => item.Id == "window-" + handle.ToString("X", CultureInfo.InvariantCulture));
        if (target is null) return await CaptureLayoutAsync(fileName);
        var shot = await screenshots.CaptureAsync(target, CancellationToken.None);
        var path = Path.Combine(App.Current.DataDirectory, fileName);
        await File.WriteAllBytesAsync(path, shot.Content);
        return new { path, shot.Width, shot.Height };
    }

    /// <summary>Renders the page's own XAML into a PNG in the data folder.</summary>
    private async Task<object> CaptureLayoutAsync(string fileName)
    {
        LayoutRoot.UpdateLayout();
        await Task.Delay(150);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(LayoutRoot);
        var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
        var path = Path.Combine(App.Current.DataDirectory, fileName);
        using (var file = File.Create(path))
        using (var stream = file.AsRandomAccessStream())
        {
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
            await encoder.FlushAsync();
        }
        return new { path, bitmap.PixelWidth, bitmap.PixelHeight };
    }
}
