using System.Text.Json;

namespace Missum.App.Services;

/// <summary>
/// Leaves a trace when a display preference flips, so a silent change of "Denkprozess anzeigen" can be
/// attributed afterwards. Holds no content, only the old and new value, the client and the revision.
/// </summary>
internal static class PreferenceChangeLog
{
    internal const string FileName = "preference-changes.jsonl";
    private static readonly object Gate = new();

    internal static void Record(string dataDirectory, SettingsChangedEventArgs change, string clientId)
    {
        if (change.Previous.IsReasoningVisible == change.Current.IsReasoningVisible) return;
        try
        {
            var directory = Path.Combine(dataDirectory, "Diagnostics");
            Directory.CreateDirectory(directory);
            var entry = JsonSerializer.Serialize(new
            {
                at = DateTimeOffset.UtcNow, preference = "isReasoningVisible",
                previous = change.Previous.IsReasoningVisible, current = change.Current.IsReasoningVisible,
                clientId, revision = change.Current.PreferencesRevision,
            });
            lock (Gate) File.AppendAllText(Path.Combine(directory, FileName), entry + Environment.NewLine);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }
}
