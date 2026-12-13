using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class RunWakeLockTests
{
    private static MissumAiAssistantUpdate Update(MissumAiAssistantUpdateKind kind, Guid id, ChatRole role = ChatRole.Assistant)
        => new(kind, new ChatMessage(id, Guid.Empty, role, "", MessageStatus.Streaming, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    [Fact]
    public void TheScreenStaysAwakeUntilTheLastRunEnds()
    {
        var calls = new List<bool>();
        var now = DateTimeOffset.UtcNow;
        using var wake = new RunWakeLock(calls.Add, () => now);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();

        wake.Observe(Update(MissumAiAssistantUpdateKind.Started, first, ChatRole.User));
        Assert.False(wake.IsHeld);
        wake.Observe(Update(MissumAiAssistantUpdateKind.Started, first));
        wake.Observe(Update(MissumAiAssistantUpdateKind.Status, second));
        wake.Observe(Update(MissumAiAssistantUpdateKind.Delta, first));
        Assert.True(wake.IsHeld);
        wake.Observe(Update(MissumAiAssistantUpdateKind.Completed, first));
        Assert.True(wake.IsHeld);
        wake.Observe(Update(MissumAiAssistantUpdateKind.Failed, second));
        Assert.False(wake.IsHeld);
        Assert.Equal([true, false], calls);

        // A run whose end was never seen does not keep the screen on forever.
        wake.Observe(Update(MissumAiAssistantUpdateKind.Status, first));
        now += RunWakeLock.StaleAfter + TimeSpan.FromMinutes(1);
        wake.Observe(Update(MissumAiAssistantUpdateKind.Cancelled, second));
        Assert.False(wake.IsHeld);
    }

    [Fact]
    public void TheWindowsPowerRequestCanBeSetAndCleared()
    {
        WindowsPowerRequest.Apply(true);
        WindowsPowerRequest.Apply(false);
    }
}
