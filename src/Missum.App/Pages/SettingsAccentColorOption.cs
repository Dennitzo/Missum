using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed class SettingsAccentColorOption(string name, string value, Windows.UI.Color color)
{
    public string Name { get; } = name;
    public string DisplayName => NativeText.Get(Name);

    public string Value { get; } = value;

    public Brush PreviewBrush { get; } = new SolidColorBrush(color);
}
