using Missum.App.Services;
using Missum.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private Func<Task<bool>>? _commitOpenContextLimit;
    private readonly ContextLimitCommitQueue _contextLimitCommits = new();

    private Task<bool> CommitContextLimitBeforeSendAsync() =>
        _commitOpenContextLimit?.Invoke() ?? _contextLimitCommits.Pending;

    private void AddContextLimitSlider(StackPanel panel, Flyout flyout, ComposerReasoningOptions? options)
    {
        if (options is null || options.MaximumContextTokens < 2048) return;
        var selected = options.SelectedContextTokens;
        var changed = false;
        static string ContextLabel(int count) => NativeText.Format("Kontextlimit: {0:N0}", "Context limit: {0:N0}", count);
        var caption = new TextBlock { Text = ContextLabel(selected), FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeBrush("MissumTextBrush", 248), Margin = new(0, 12, 0, 0) };
        panel.Children.Add(caption);
        panel.Children.Add(new TextBlock { Text = NativeText.Format("Modellmaximum: {0:N0}", "Model maximum: {0:N0}", options.MaximumContextTokens), FontSize = 12,
            Foreground = ThemeBrush("MissumMutedTextBrush", 185), HorizontalAlignment = HorizontalAlignment.Center });
        var slider = new Slider { Minimum = 2048, Maximum = options.MaximumContextTokens, Value = selected,
            StepFrequency = 1, IsThumbToolTipEnabled = false, IsEnabled = !_running };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, NativeText.Get("Kontexttoken-Limit"));
        panel.Children.Add(new NativeComposerSlider(slider));
        slider.ValueChanged += (_, args) => { selected = (int)Math.Round(args.NewValue); changed = true; caption.Text = ContextLabel(selected); };
        AddMtpSwitch(panel, flyout, options);
        if (_running) panel.Children.Add(new TextBlock { Text = NativeText.Get("Nach Ende des laufenden Auftrags änderbar."), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var lastRequested = options.SelectedContextTokens;
        Task<bool>? lastCommit = null;
        async Task<bool> SaveAsync(int value)
        {
            try
            {
                await _settings.UpdateAsync(current => current with { ContextLimitsByModel = new(current.ContextLimitsByModel, StringComparer.OrdinalIgnoreCase)
                    { [options.ModelId] = value } });
                if (!_disposed && ActiveSubagent is null && ModelRole == options.Role && _settings.Current.SelectedModel == options.ModelId)
                {
                    if (_reasoning?.ModelId == options.ModelId) _reasoning = _reasoning with { SelectedContextTokens = value };
                    UpdateContext(System.Text.Json.JsonSerializer.SerializeToElement(new { contextLimit = value }));
                }
                return true;
            }
            catch (Exception exception)
            {
                if (!_disposed) ShowError(exception.Message);
                return false;
            }
        }
        Task<bool> Commit()
        {
            if (!changed || lastCommit is not null && selected == lastRequested
                && (!ReferenceEquals(lastCommit, _contextLimitCommits.Pending) || !lastCommit.IsCompleted
                    || lastCommit.IsCompletedSuccessfully && lastCommit.Result))
                return _contextLimitCommits.Pending;
            lastRequested = selected;
            var value = selected;
            return lastCommit = _contextLimitCommits.Enqueue(() => SaveAsync(value));
        }
        Func<Task<bool>> commit = Commit;
        _commitOpenContextLimit = commit;
        flyout.Closed += async (_, _) =>
        {
            var save = commit();
            if (ReferenceEquals(_commitOpenContextLimit, commit)) _commitOpenContextLimit = null;
            await save;
        };
    }
}
