using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Controls;

/// <summary>
/// A clickable card in the look of a chat attachment: icon, name, one line of details and „Öffnen“ on the right.
/// The settings use it for the projects of the memory and for the skills; a click opens the item as its own page.
/// </summary>
/// <remarks>
/// The card has exactly one hover effect. A standard Button template swaps background and border on PointerOver
/// (under Liquid Glass to the glass acrylic and the accent rim) while the card keeps its own translucent surface,
/// so several effects ran at once and the colors flickered. The card therefore uses a template without visual
/// states and shows hover as one tint layer, driven by <see cref="PointerHover"/>: bubbled enter/exit events of
/// the icon and texts never switch it off and on.
/// </remarks>
internal static class NativeOpenCard
{
    private const double Radius = 12;

    /// <summary>Background, border and content only: no PointerOver/Pressed states that change the card.</summary>
    private const string TemplateXaml = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
          <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="{TemplateBinding CornerRadius}">
            <ContentPresenter Content="{TemplateBinding Content}" Padding="{TemplateBinding Padding}"
                              HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch" />
          </Border>
        </ControlTemplate>
        """;

    public static Button Create(string glyph, string iconKey, string title, string details, Action open)
    {
        var row = new Grid { ColumnSpacing = 12, Margin = new Thickness(12) };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new FontIcon
        {
            Glyph = glyph, FontSize = 20, Foreground = NativeIconPalette.BrushFor(iconKey), VerticalAlignment = VerticalAlignment.Center,
        });
        var labels = new StackPanel { Spacing = 3 };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 14, Foreground = NativeThemeBrushes.Text, TextTrimming = TextTrimming.CharacterEllipsis });
        labels.Children.Add(new TextBlock { Text = details, FontSize = 12, Foreground = NativeThemeBrushes.MutedText, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(labels, 1);
        row.Children.Add(labels);
        var label = new TextBlock { Text = NativeText.Get("Öffnen"), FontSize = 12, Foreground = NativeThemeBrushes.MutedText, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 2);
        row.Children.Add(label);

        // The single hover effect: a tint of the text color over the whole card, faded in and out.
        var hover = new Border
        {
            CornerRadius = new CornerRadius(Radius - 1),
            Background = HoverTint(),
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) },
        };
        // Transparent, not null: the whole card is hit-testable, also the empty space between the texts and „Öffnen“.
        var content = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        content.Children.Add(hover);
        content.Children.Add(row);

        var button = new Button
        {
            Template = (ControlTemplate)XamlReader.Load(TemplateXaml),
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(Radius),
            BorderThickness = new Thickness(1),
            BorderBrush = NativeThemeBrushes.Resource("MissumStrokeBrush", 55),
            Background = NativeThemeBrushes.Resource("MissumLayerBrush", 33),
            UseSystemFocusVisuals = true,
        };
        PointerHover.Track(button, hovered => hover.Opacity = hovered ? 1 : 0);
        button.ActualThemeChanged += (_, _) => hover.Background = HoverTint();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, title + ", " + details);
        button.Click += (_, _) => open();
        return button;
    }

    /// <summary>The hover tint of cards and list items: the text color at low opacity, a plain color in every theme.</summary>
    internal static SolidColorBrush HoverTint()
    {
        var text = NativeThemeBrushes.Text.Color;
        return new SolidColorBrush(Windows.UI.Color.FromArgb(0x14, text.R, text.G, text.B));
    }
}
