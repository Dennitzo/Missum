using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ReasoningPreferenceScopeTests
{
    [Fact]
    public void FrozenRunStillSeesTheLiveDisplayPreference()
    {
        var live = new AppSettings { IsReasoningVisible = true, SelectedModel = "new" };
        using var frozen = AssistantClientExecutionScope.EnterFrozen(new AppSettings { IsReasoningVisible = false, SelectedModel = "old" });
        Assert.False(AssistantClientExecutionScope.Resolve(live).IsReasoningVisible);
        Assert.True(AssistantClientExecutionScope.ResolveLive(live).IsReasoningVisible);
    }

    [Fact]
    public void OnlyAChangeOfTheReasoningSwitchIsLogged()
    {
        var directory = Path.Combine(Path.GetTempPath(), "missum-preference-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            var on = new AppSettings { IsReasoningVisible = true, PreferencesRevision = 7 };
            PreferenceChangeLog.Record(directory, new(on, on with { Theme = on.Theme }, false), "desktop");
            Assert.False(Directory.Exists(directory));
            PreferenceChangeLog.Record(directory, new(on, on with { IsReasoningVisible = false, PreferencesRevision = 8 }, true), "mac");
            using var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(
                Path.Combine(directory, "Diagnostics", PreferenceChangeLog.FileName))));
            Assert.Equal("isReasoningVisible", entry.RootElement.GetProperty("preference").GetString());
            Assert.True(entry.RootElement.GetProperty("previous").GetBoolean());
            Assert.False(entry.RootElement.GetProperty("current").GetBoolean());
            Assert.Equal("mac", entry.RootElement.GetProperty("clientId").GetString());
            Assert.Equal(8, entry.RootElement.GetProperty("revision").GetInt64());
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
