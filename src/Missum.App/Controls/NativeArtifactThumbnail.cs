using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Controls;

/// <summary>
/// One file of the chat as a small tile that is a single button: a picture or a frame of a video in its own shape, any
/// other file with its icon and name.
/// </summary>
internal sealed class NativeArtifactThumbnail : IDisposable
{
    internal const double TileHeight = 80;
    // Every usual shape from a phone screenshot to a cinema picture is shown complete; only longer strips are cropped.
    private const double MinimumWidth = 40, MaximumWidth = 192;
    private const double NamedWidth = 148;
    private const double Radius = 8;

    private readonly Image _image = new()
    {
        Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Border _play = new()
    {
        Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(170, 0, 0, 0)),
        Child = new FontIcon { Glyph = "\uF5B0", FontSize = 12, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
    };
    private readonly FontIcon _icon = new() { FontSize = 20 };
    private readonly TextBlock _name = new()
    {
        FontSize = 12, Foreground = NativeThemeBrushes.Text, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 10, 8),
    };
    private string? _signature;
    private string _label = "";
    private bool _resolvedLabels;
    private CancellationTokenSource? _loading;

    internal NativeArtifactThumbnail(Action open)
    {
        var content = new Grid { CornerRadius = new CornerRadius(Radius - 1) };
        content.Children.Add(_image);
        content.Children.Add(_play);
        content.Children.Add(_icon);
        content.Children.Add(_name);
        Button = NativeOpenCard.Surface(content, "", open, radius: Radius, tintOnTop: true);
        Button.Height = TileHeight;
        Button.HorizontalAlignment = HorizontalAlignment.Left;
    }

    internal Button Button { get; }
    internal Image Image => _image;
    /// <summary>The file has a picture to show, which may still be loading.</summary>
    internal bool IsVisual { get; private set; }
    internal bool IsVideo { get; private set; }
    internal bool HasPicture => _image.Source is not null;
    /// <summary>Why the picture is missing; the tooltip says it.</summary>
    internal string Failure { get; private set; } = "";
    internal bool IsLoadingPicture => _loading is not null;
    /// <summary>The automatic attempts are used up; opening the file starts them anew.</summary>
    internal bool GaveUp { get; set; }
    internal long Version { get; private set; }

    /// <summary>The width of a picture's tile. Unknown shapes start as a square.</summary>
    internal static double WidthOf(double ratio) =>
        ratio > 0 && double.IsFinite(ratio) ? Math.Clamp(Math.Round(TileHeight * ratio), MinimumWidth, MaximumWidth) : TileHeight;

    /// <summary>The file as the message describes it. An unchanged one keeps its picture during response streaming.</summary>
    internal void Update(string name, string contentType, long? length, string sha256)
    {
        var signature = name + "\0" + contentType + "\0" + length + "\0" + sha256;
        if (_signature != signature)
        {
            _signature = signature;
            CancelLoading();
            _resolvedLabels = GaveUp = false;
            IsVideo = contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
            IsVisual = IsVideo || contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            Reset();
        }
        if (!_resolvedLabels) UpdateLabels(name, contentType, length);
    }

    /// <summary>The name and size of the stored original; the message only knows what it was told.</summary>
    internal void UpdateResolvedLabels(string name, string contentType, long? length)
    {
        _resolvedLabels = true;
        UpdateLabels(name, contentType, length);
    }

    internal (long Version, CancellationToken Token) BeginLoading()
    {
        CancelLoading();
        _loading = new CancellationTokenSource();
        Reset();
        return (Version, _loading.Token);
    }

    internal void EndLoading(long version)
    {
        if (Version != version) return;
        _loading?.Dispose();
        _loading = null;
    }

    internal void CancelLoading()
    {
        Version++;
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }

    public void Dispose() => CancelLoading();

    internal void Show(ImageSource picture, double ratio)
    {
        _image.Source = picture;
        SetFailure("");
        Button.Width = WidthOf(ratio);
        _icon.Visibility = _name.Visibility = Visibility.Collapsed;
        _play.Visibility = IsVideo ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The tile already has the width its picture will need.</summary>
    internal void ExpectShape(double ratio) => Button.Width = WidthOf(ratio);

    /// <summary>Another attempt follows; the tile keeps its place until then.</summary>
    internal void ShowRetry(string reason) => SetFailure(reason);

    /// <summary>A file without a picture: its icon and name, and in the tooltip why, if it should have one.</summary>
    internal void ShowNamed(string reason = "")
    {
        _image.Source = null;
        SetFailure(reason);
        Button.Width = NamedWidth;
        _play.Visibility = Visibility.Collapsed;
        _icon.Visibility = _name.Visibility = Visibility.Visible;
        _icon.Opacity = 1;
        _icon.HorizontalAlignment = HorizontalAlignment.Left;
        _icon.VerticalAlignment = VerticalAlignment.Top;
        _icon.Margin = new Thickness(10, 9, 0, 0);
    }

    private void Reset()
    {
        if (!IsVisual)
        {
            ShowNamed();
            return;
        }
        _image.Source = null;
        SetFailure("");
        Button.Width = TileHeight;
        _name.Visibility = _play.Visibility = Visibility.Collapsed;
        _icon.Visibility = Visibility.Visible;
        _icon.Opacity = .5;
        _icon.HorizontalAlignment = HorizontalAlignment.Center;
        _icon.VerticalAlignment = VerticalAlignment.Center;
        _icon.Margin = default;
    }

    private void UpdateLabels(string name, string contentType, long? length)
    {
        _name.Text = string.IsNullOrWhiteSpace(name) ? NativeText.Get("Erzeugte Datei") : name;
        var iconKey = NativeIconPalette.FileKey(name);
        _icon.Foreground = NativeIconPalette.BrushFor(iconKey);
        _icon.Glyph = iconKey switch
        {
            "pdf" => "\uEA90", "image" => "\uEB9F", "audio" => "\uE767", "video" => "\uE714",
            "code" => "\uE943", _ => "\uE8A5",
        };
        var extension = Path.GetExtension(name).TrimStart('.');
        var format = extension.Length is > 0 and <= 12 && extension.All(char.IsLetterOrDigit)
            ? extension.ToUpperInvariant() : string.IsNullOrWhiteSpace(contentType) ? NativeText.Get("Datei") : contentType;
        _label = length is { } bytes ? format + " · " + FormatSize(bytes) : format;
        Describe();
    }

    private void SetFailure(string reason)
    {
        if (Failure == reason) return;
        Failure = reason;
        Describe();
    }

    private void Describe()
    {
        AutomationProperties.SetName(Button, $"{_name.Text}, {_label}, " + NativeText.Select("öffnen", "open"));
        AutomationProperties.SetHelpText(Button, Failure);
        ToolTipService.SetToolTip(Button, _name.Text + "\n" + _label + (Failure.Length > 0 ? "\n" + Failure : ""));
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString("N0", CultureInfo.CurrentCulture) + " B",
        < 1024 * 1024 => (bytes / 1024d).ToString("N1", CultureInfo.CurrentCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / (1024d * 1024)).ToString("N1", CultureInfo.CurrentCulture) + " MB",
        _ => (bytes / (1024d * 1024 * 1024)).ToString("N1", CultureInfo.CurrentCulture) + " GB",
    };
}
