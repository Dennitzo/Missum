using Missum.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    internal const string MtpSwitchLabel = "MTP aktivieren";

    // Shown for every model the AI server reports a speculative head or draft for (MTP, DSpark, DFlash);
    // the server decides that from the model files, so new models need no change here.
    private void AddMtpSwitch(StackPanel panel, Flyout flyout, ComposerReasoningOptions options,
        Func<string, bool, CancellationToken, Task<Missum.Ai.Contracts.ModelMtpResponse>>? apply = null)
    {
        if (options.MtpEnabled is not { } enabled) return;
        var selected = enabled;
        TextBlock Label() => new() { Text = NativeText.Get(MtpSwitchLabel), FontSize = 13,
            Foreground = ThemeBrush("MissumTextBrush", 248), VerticalAlignment = VerticalAlignment.Center };
        var toggle = new ToggleSwitch { IsOn = enabled, IsEnabled = !_running, OnContent = Label(), OffContent = Label(),
            HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 0, Margin = new(0, 8, 0, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, NativeText.Get(MtpSwitchLabel));
        ToolTipService.SetToolTip(toggle, NativeText.Get(
            "Beschleunigt die Ausgabe über den MTP-Kopf oder das Draft-Modell. Nach einer Änderung lädt das Modell beim nächsten Auftrag neu."));
        toggle.Toggled += (_, _) => selected = toggle.IsOn;
        panel.Children.Add(toggle);
        apply ??= (model, value, token) => App.Current.GetService<MissumAiAssistantService>().SetModelMtpAsync(model, value, token);
        async Task<bool> ApplyAsync(bool value)
        {
            try
            {
                var result = await apply(options.ModelId, value, _lifetime.Token);
                if (_disposed) return true;
                if (!result.Applied)
                    ShowError(NativeText.Get(result.Reason == "model_busy"
                        ? "MTP lässt sich erst ändern, wenn das Modell nicht mehr arbeitet."
                        : "MTP konnte auf dem AI-Server nicht umgestellt werden."));
                if (_reasoning?.ModelId == options.ModelId) _reasoning = _reasoning with { MtpEnabled = result.Enabled };
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) { if (!_disposed) ShowError(exception.Message); }
            return true; // A failed switch keeps the previous state and never blocks sending.
        }
        flyout.Closed += async (_, _) =>
        {
            if (selected == enabled) return;
            var value = enabled = selected;
            // Send awaits this queue, so a prompt never races the reload the switch causes.
            await _contextLimitCommits.Enqueue(() => ApplyAsync(value));
        };
    }
}
