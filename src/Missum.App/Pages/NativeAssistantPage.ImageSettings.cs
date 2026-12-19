using Missum.Ai.Contracts;
using Missum.App.Controls;
using Missum.Core.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

/// <summary>
/// "Bild erstellen" from the + menu: next to its chip a second chip opens Upscale, Filter, Format and Auflösung.
/// The choice goes as a readable first line "[Bild: …]" in front of the prompt; Missum generates in the format and
/// applies the remaining settings when it saves the image (Services/ImageSettingsProcessor.cs).
/// </summary>
public sealed partial class NativeAssistantPage
{
    private Button? _imageSettingsChip;
    private readonly Dictionary<string, string> _imageChoices = new(StringComparer.Ordinal);

    internal ImageSettings ComposerImageSettings => ImageSettings.FromChoices(_imageChoices);

    /// <summary>English texts of the settings (the values themselves stay German in the prompt line).</summary>
    private static readonly Dictionary<string, string> ImageSettingEnglish = new(StringComparer.Ordinal)
    {
        ["Auflösung"] = "Resolution", ["Schwarzweiß"] = "Black and white", ["Kühl"] = "Cool", ["Mehr Kontrast"] = "More contrast",
        ["Weich"] = "Soft",
    };

    private static string ImageSettingText(string german) =>
        NativeText.IsEnglish && ImageSettingEnglish.TryGetValue(german, out var english) ? english : german;

    /// <summary>A setting chip: one value per group, a second click clears it.</summary>
    private static ToggleButton ImageChoiceChip(string label, bool isChecked) => new()
    {
        Content = label, FontSize = 12, Height = 26, Padding = new Thickness(10, 0, 10, 1), CornerRadius = new CornerRadius(13),
        IsChecked = isChecked,
    };

    private void UpdateImageSettingsChip()
    {
        var visible = _selectedActions.Contains(BuiltInActionIds.GenerateImage);
        if (!visible && _imageSettingsChip is null) return;
        var chip = _imageSettingsChip ??= CreateImageSettingsChip();
        chip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var settings = ComposerImageSettings;
        var summary = settings.IsEmpty ? NativeText.Select("Einstellungen", "Settings")
            : string.Join(" · ", settings.Choices().Values.Select(static value => ImageSettingText(value)));
        ((TextBlock)((StackPanel)chip.Content).Children[1]).Text = summary;
        var name = NativeText.Select("Bildeinstellungen: ", "Image settings: ") + summary;
        AutomationProperties.SetName(chip, name);
        ToolTipService.SetToolTip(chip, NativeText.Select("Upscale, Filter, Format und Auflösung für „Bild erstellen“", "Upscale, filter, format and resolution for “Generate image”"));
    }

    private Button CreateImageSettingsChip()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        content.Children.Add(new FontIcon { Glyph = "", FontSize = 13, Foreground = NativeIconPalette.BrushFor("image") });
        content.Children.Add(new TextBlock { FontSize = 13, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var chip = new Button
        {
            Content = content, Height = 28, MinHeight = 28, Padding = new Thickness(9, 3, 10, 3), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(14), VerticalAlignment = VerticalAlignment.Center, Foreground = NativeThemeBrushes.MutedText,
            Background = ThemeBrush("MissumLayerStrongBrush", 40),
        };
        chip.Click += (_, _) => ShowImageSettingsFlyout(chip);
        var row = (Panel)SelectedToolChip.Parent;
        row.Children.Insert(row.Children.IndexOf(SelectedToolChip) + 1, chip);
        return chip;
    }

    private void ShowImageSettingsFlyout(FrameworkElement anchor)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
        var style = new Style(typeof(FlyoutPresenter));
        // Opaque like every menu (also with Liquid Glass), so the settings stay readable.
        style.Setters.Add(new Setter(Control.BackgroundProperty, ThemeBrush("MissumMenuBrush", 43)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(18)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ThemeBrush("MissumMenuStrokeBrush", 49)));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 640d));
        flyout.FlyoutPresenterStyle = style;
        flyout.Content = ImageSettingsPanel(() => UpdateImageSettingsChip());
        flyout.ShowAt(anchor);
    }

    /// <summary>The four setting groups as chips; one value per group, a second click clears it.</summary>
    internal StackPanel ImageSettingsPanel(Action changed)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Select("Bild erstellen · nur gewählte Einstellungen werden angewendet", "Generate image · only chosen settings are applied"),
            FontSize = 12, Foreground = NativeThemeBrushes.MutedText,
        });
        foreach (var option in ImageSettings.Options)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = ImageSettingText(option.Label), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Foreground = NativeThemeBrushes.MutedText,
            });
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var toggles = new List<ToggleButton>();
            foreach (var value in option.Values)
            {
                var label = ImageSettingText(value);
                var chip = ImageChoiceChip(label, _imageChoices.TryGetValue(option.Id, out var chosen) && chosen == value);
                AutomationProperties.SetName(chip, ImageSettingText(option.Label) + " " + label);
                var (id, picked) = (option.Id, value);
                chip.Click += (_, _) =>
                {
                    if (chip.IsChecked == true) _imageChoices[id] = picked;
                    else _imageChoices.Remove(id);
                    foreach (var other in toggles) other.IsChecked = ReferenceEquals(other, chip) && chip.IsChecked == true;
                    changed();
                };
                toggles.Add(chip);
                chips.Children.Add(chip);
            }
            Grid.SetColumn(chips, 1);
            row.Children.Add(chips);
            panel.Children.Add(row);
        }
        return panel;
    }

    /// <summary>The prompt as sent: the settings line in front when "Bild erstellen" has settings.</summary>
    private string WithImageSettings(string prompt, string? selectedAction) =>
        selectedAction == BuiltInActionIds.GenerateImage && !ComposerImageSettings.IsEmpty
            ? ComposerImageSettings.ToPromptLine() + "\n" + prompt : prompt;

    internal void ChooseComposerImageSettingForSmoke(string option, string value)
    {
        _imageChoices[option] = value;
        UpdateImageSettingsChip();
    }

    internal Button? ImageSettingsChipForSmoke => _imageSettingsChip;
}
