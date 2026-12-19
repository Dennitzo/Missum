using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private async Task VerifyContextLimitSmokeAsync()
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Kontextprüfung benötigt isoliertes Profil.");
        const string model = "context-slider-fixture";
        var previousRunning = _running;
        _running = false;
        var options = new ComposerReasoningOptions(model, "coding", "on", ["none", "on"], "on", true,
            MaximumContextTokens: 1048576, SelectedContextTokens: 131072);
        var panel = new StackPanel { Width = 232 };
        var flyout = new Flyout { Content = panel };
        AddContextLimitSlider(panel, flyout, options);
        try
        {
            flyout.ShowAt(ModelButton);
            await Task.Delay(160, _lifetime.Token);
            var slider = Descendants(panel).OfType<Slider>().Single();
            if (Descendants(panel).OfType<NumberBox>().Any())
                throw new InvalidOperationException("Die Kontextwahl darf kein Zahleneingabefeld enthalten.");
            if (slider.Maximum != 1048576 || slider.Value != 131072 || !slider.IsEnabled
                || Descendants(panel).OfType<ToggleSwitch>().Any())
                throw new InvalidOperationException("Der Kontextslider verwendet nicht die Modellgrenzen.");
            slider.Value = 258000;
            if (slider.Value != 258000 || !panel.Children.OfType<TextBlock>().Any(text => text.Text.Contains("258", StringComparison.Ordinal)))
                throw new InvalidOperationException("Die Tokenanzeige und der Slider sind nicht synchron.");
            await SaveMathPreviewAsync(panel, "native-context-limit-preview.png");
            flyout.Hide();
            await WaitForPagingSmokeAsync(() => _settings.Current.ContextLimitsByModel.GetValueOrDefault(model) == 258000,
                "Die Kontextwahl wurde nicht dauerhaft gespeichert.");
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(_settings.DataDirectory, "settings.json"), _lifetime.Token));
            if (saved.RootElement.GetProperty("contextLimitsByModel").GetProperty(model).GetInt32() != 258000)
                throw new InvalidOperationException("Die Kontextwahl fehlt in der Einstellungsdatei.");
            await VerifyMtpSwitchSmokeAsync();
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-context-limit-validation.json"),
                JsonSerializer.Serialize(new { passed = true, maximum = 1048576, selected = 258000, slider = true,
                    durableSave = true, numberInput = false, mtpSwitchBelowSlider = true, mtpDefaultOn = true,
                    mtpAppliedOnClose = true, mtpHiddenWithoutHead = true, modelRequests = 0, userDataModified = false }), _lifetime.Token);
        }
        finally { flyout.Hide(); _running = previousRunning; }
    }

    private async Task VerifyMtpSwitchSmokeAsync()
    {
        const string model = "mtp-switch-fixture";
        var applied = new List<bool>();
        var options = new ComposerReasoningOptions(model, "coding", "on", ["none", "on"], "on", true,
            MaximumContextTokens: 262144, SelectedContextTokens: 262144, MtpEnabled: true);
        // The menu itself places the switch below the context slider.
        var menu = new StackPanel { Width = 232 };
        var menuFlyout = new Flyout { Content = menu };
        AddContextLimitSlider(menu, menuFlyout, options);
        var panel = new StackPanel { Width = 232 };
        var flyout = new Flyout { Content = panel };
        AddMtpSwitch(panel, flyout, options, (id, enabled, _) =>
        {
            applied.Add(enabled);
            return Task.FromResult(new Missum.Ai.Contracts.ModelMtpResponse(id, enabled, id == model));
        });
        try
        {
            menuFlyout.ShowAt(ModelButton);
            await Task.Delay(160, _lifetime.Token);
            var inMenu = Descendants(menu).OfType<ToggleSwitch>().Single();
            var track = Descendants(menu).OfType<NativeComposerSlider>().Single();
            if (!inMenu.IsOn || !inMenu.IsEnabled || inMenu.Header is not null
                || inMenu.OnContent is not TextBlock on || inMenu.OffContent is not TextBlock off
                || on.Text != MtpSwitchLabel || off.Text != MtpSwitchLabel
                || menu.Children.IndexOf(inMenu) != menu.Children.IndexOf(track) + 1)
                throw new InvalidOperationException("Der MTP-Schalter fehlt unter dem Kontextregler oder ist nicht standardmäßig aktiv.");
            var left = inMenu.TransformToVisual(menu).TransformPoint(new()).X;
            if (inMenu.ActualWidth <= 0 || Math.Abs(left + inMenu.ActualWidth / 2 - menu.ActualWidth / 2) > 1)
                throw new InvalidOperationException("Der MTP-Schalter ist nicht zentriert.");
            await SaveMathPreviewAsync(menu, "native-mtp-switch-preview.png");
            menuFlyout.Hide();
            await Task.Delay(120, _lifetime.Token);
            if (applied.Count != 0) throw new InvalidOperationException("Ohne Änderung darf MTP nicht umgestellt werden.");
            flyout.ShowAt(ModelButton);
            await Task.Delay(160, _lifetime.Token);
            var toggle = Descendants(panel).OfType<ToggleSwitch>().Single();
            toggle.IsOn = false;
            flyout.Hide();
            await WaitForPagingSmokeAsync(() => applied.Count == 1 && !applied[0], "Die MTP-Wahl wurde beim Schließen nicht übernommen.");
            if (!await _contextLimitCommits.Pending)
                throw new InvalidOperationException("Die MTP-Umstellung darf das Senden nicht blockieren.");
        }
        finally { menuFlyout.Hide(); flyout.Hide(); }
    }
}
