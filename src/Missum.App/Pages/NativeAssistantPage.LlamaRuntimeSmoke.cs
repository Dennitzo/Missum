using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_LLAMACARD=1: the settings card „Unsloth llama.cpp“ and its update service. Run with
/// ASSISTANT_STACK_DATA_ROOT on a temporary copy of the pin (so the real pin is never changed) and
/// ASSISTANT_LLAMA_INSTALL_ROOT on the installed builds. Checks the status, the „already current“ update and – with
/// the pin on an older build – the rollback: the smoke instance may not restart the runtime, so the new build fails
/// after pinning and the previous one must be pinned again. Writes native-llama-card-validation.json.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private static readonly JsonSerializerOptions LlamaCardSmokeJson = new() { WriteIndented = true };

    private async Task VerifyLlamaRuntimeCardSmokeAsync()
    {
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?> { ["checks"] = checks };
        try
        {
            var profile = App.Current.RuntimeProfile;
            var pinFile = Path.Combine(profile.StackDataRoot, "native-llama-server.path");
            report["stackDataRoot"] = profile.StackDataRoot;
            checks["isolatedPin"] = !profile.StackDataRoot.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), StringComparison.OrdinalIgnoreCase);
            if (checks["isolatedPin"] is false) throw new InvalidOperationException("Der Smoke braucht ASSISTANT_STACK_DATA_ROOT auf einer Kopie der Festlegung.");

            // The settings page as a full-window layer, like when it is opened.
            var overlay = new Grid { Background = ThemeBrush("MissumBackgroundBrush", 24) };
            Grid.SetRowSpan(overlay, Math.Max(1, LayoutRoot.RowDefinitions.Count));
            Grid.SetColumnSpan(overlay, Math.Max(1, LayoutRoot.ColumnDefinitions.Count));
            LayoutRoot.Children.Add(overlay);
            var (state, detail, canUpdate, card) = await SettingsPage.ShowLlamaRuntimeCardForSmokeAsync(overlay);
            report["status"] = new { state, detail, canUpdate };
            // The button is the status: no separate status pill any more.
            checks["statusShown"] = state is "llama.cpp ist aktuell" or "Jetzt aktualisieren" && detail.Contains("Installiert: b", StringComparison.Ordinal)
                && canUpdate == (state == "Jetzt aktualisieren");
            await Task.Delay(500);
            card.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.3, AnimationDesired = false });
            await Task.Delay(700);
            report["card"] = await CaptureWindowAsync("llama-card.png");

            var service = App.Current.GetService<LlamaRuntimeUpdateService>();
            var messages = new List<string>();
            var pinned = (await File.ReadAllTextAsync(pinFile)).Trim();
            if (state == "llama.cpp ist aktuell")
            {
                var build = await service.UpdateAsync(new Progress<string>(messages.Add), CancellationToken.None);
                await Task.Delay(200);
                report["currentUpdate"] = new { build, messages = messages.ToArray() };
                checks["alreadyCurrent"] = messages.Contains("Der Build ist bereits aktuell.") && (await File.ReadAllTextAsync(pinFile)).Trim() == pinned;
            }

            // Rollback: pinned to an older build, the update pins the new one, the restart fails, the old one comes back.
            var older = Directory.EnumerateFiles(Path.Combine(Environment.GetEnvironmentVariable("ASSISTANT_LLAMA_INSTALL_ROOT")!, "versions"), "llama-server.exe", SearchOption.AllDirectories)
                .FirstOrDefault(path => !path.Contains("-mix-", StringComparison.Ordinal));
            if (older is not null)
            {
                var manifest = Path.Combine(Environment.GetEnvironmentVariable("ASSISTANT_LLAMA_INSTALL_ROOT")!, "current-release.json");
                var manifestBefore = await File.ReadAllTextAsync(manifest);
                await File.WriteAllTextAsync(pinFile, older + Environment.NewLine);
                messages.Clear();
                string? failure = null;
                try { await service.UpdateAsync(new Progress<string>(messages.Add), CancellationToken.None); }
                catch (InvalidOperationException exception) { failure = exception.Message; }
                await Task.Delay(200);
                var after = (await File.ReadAllTextAsync(pinFile)).Trim();
                report["rollback"] = new { older, failure, after, messages = messages.ToArray() };
                // The smoke instance may not start runtimes, so restarting the previous build fails here too; what counts is
                // that the previous build is pinned again and the manifest restored.
                checks["rollbackRestoresPreviousBuild"] = failure?.StartsWith("Der neue Build funktioniert nicht", StringComparison.Ordinal) == true
                    && messages.Contains("Der neue Build funktioniert nicht – der bisherige wird wiederhergestellt …")
                    && string.Equals(after, older, StringComparison.OrdinalIgnoreCase)
                    && await File.ReadAllTextAsync(manifest) == manifestBefore;
                await File.WriteAllTextAsync(pinFile, pinned + Environment.NewLine);
            }
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-llama-card-validation.json"), JsonSerializer.Serialize(report, LlamaCardSmokeJson));
        }
        if (checks.Any(pair => pair.Value is false))
            throw new InvalidOperationException("llama.cpp-Karte: check failed: " + JsonSerializer.Serialize(checks));
    }
}
