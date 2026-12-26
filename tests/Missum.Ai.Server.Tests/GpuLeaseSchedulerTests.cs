using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Audio;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runtime;

namespace Missum.Ai.Server.Tests;

public sealed class GpuLeaseSchedulerTests
{
    [Fact]
    public async Task SchedulerAllowsExactlyOneGpuLease()
    {
        using var context = new TestServerContext();
        using var scheduler = new GpuLeaseScheduler(context.Database, new ServerRuntimeState());
        await using var first = await scheduler.AcquireAsync("llm", "run-1");

        var secondTask = scheduler.AcquireAsync("image", "run-2");
        await Task.Delay(100);
        Assert.False(secondTask.IsCompleted);
        Assert.Equal(1, scheduler.QueueLength);

        await first.DisposeAsync();
        await using var second = await secondTask;
        Assert.Equal(0, scheduler.QueueLength);
        Assert.Equal(second.LeaseId, scheduler.ActiveLease);
        var activity = Assert.Single(scheduler.ActiveActivities);
        Assert.Equal("image", activity.Workload);
        Assert.Equal("run-2", activity.RunId);
    }

    [Fact]
    public async Task ACancelledCallerNeverLeavesALaneOccupied()
    {
        using var context = new TestServerContext();
        using var scheduler = new GpuLeaseScheduler(context.Database, new ServerRuntimeState());
        // The cancellation hits every point of the acquisition, also after the lane was already granted.
        for (var attempt = 0; attempt < 60; attempt++)
        {
            using var cancellation = new CancellationTokenSource();
            var acquiring = scheduler.AcquireAsync("subagent-prepare", "run-" + attempt, GpuLeaseMode.CodingSecondary, cancellation.Token);
            await Task.Delay(TimeSpan.FromMicroseconds(attempt * 100));
            await cancellation.CancelAsync();
            try { await (await acquiring).DisposeAsync(); }
            catch (OperationCanceledException) { }
        }
        await using var next = await scheduler.AcquireAsync("subagent", "next", GpuLeaseMode.CodingSecondary).WaitAsync(HangGuard.Limit);
        Assert.Equal(next.LeaseId, scheduler.ActiveLease);
        Assert.Equal(0, scheduler.QueueLength);
    }

    [Fact]
    public async Task SpeechRemainsAvailableWhileAnExclusiveWorkerOwnsTheGpuLane()
    {
        using var context = new TestServerContext();
        using var scheduler = new GpuLeaseScheduler(context.Database, new ServerRuntimeState());
        var general = await scheduler.AcquireAsync("llm-general", "run-general", GpuLeaseMode.Shared);
        var speech = await scheduler.AcquireAsync("live-caption", "caption-1", GpuLeaseMode.Speech);
        try
        {
            Assert.Contains(general.LeaseId, scheduler.ActiveLease, StringComparison.Ordinal);
            Assert.Contains(speech.LeaseId, scheduler.ActiveLease, StringComparison.Ordinal);
            Assert.Collection(
                scheduler.ActiveActivities.OrderBy(static activity => activity.Workload),
                activity => Assert.Equal("live-caption", activity.Workload),
                activity => Assert.Equal("llm-general", activity.Workload));

            var exclusiveWorkerTask = scheduler.AcquireAsync("image-generation", "run-image", GpuLeaseMode.Exclusive);
            await Task.Delay(100);
            Assert.False(exclusiveWorkerTask.IsCompleted);
            Assert.Equal(1, scheduler.QueueLength);

            await general.DisposeAsync();
            await using var exclusiveWorker = await exclusiveWorkerTask;
            Assert.Contains(exclusiveWorker.LeaseId, scheduler.ActiveLease, StringComparison.Ordinal);
            Assert.Contains(speech.LeaseId, scheduler.ActiveLease, StringComparison.Ordinal);
            Assert.Collection(
                scheduler.ActiveActivities.OrderBy(static activity => activity.Workload),
                activity => Assert.Equal("image-generation", activity.Workload),
                activity => Assert.Equal("live-caption", activity.Workload));
        }
        finally
        {
            await general.DisposeAsync();
            await speech.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("Wie wurde die Titelleiste umgesetzt?", UtteranceIntent.Question)]
    [InlineData("Ändere die Titelleiste in Akzentfarbe", UtteranceIntent.Instruction)]
    [InlineData("hm", UtteranceIntent.Noise)]
    public void VoiceIntentCanBeResolvedLocally(
        string text,
        UtteranceIntent expected)
    {
        var result = UtteranceIntentService.ClassifyLocally(text);

        Assert.Equal(expected, result.Intent);
        if (expected is UtteranceIntent.Question or UtteranceIntent.Instruction)
        {
            Assert.Equal(text, result.NormalizedText);
        }
    }

    [Theory]
    // NVIDIA drivers up to 5xx report whole numbers, from 6xx on decimals for the temperature.
    [InlineData("0, Quadro RTX 8000, 49152, 1688, 7, 41", 41)]
    [InlineData("1, Quadro RTX 8000, 49152, 1688, 7, 41.50", 42)]
    public void GpuStatusReadsWholeAndDecimalDriverValues(string line, int temperature)
    {
        var device = GpuStatusService.ParseDevice(line);

        Assert.Equal("Quadro RTX 8000", device.Name);
        Assert.Equal(49152, device.MemoryTotalMiB);
        Assert.Equal(1688, device.MemoryUsedMiB);
        Assert.Equal(7, device.UtilizationPercent);
        Assert.Equal(temperature, device.TemperatureCelsius);
    }

    [Theory]
    [InlineData("llm-general", "Ausgewähltes AI-Modell", "native llama")]
    [InlineData("live-caption", "Sprache wird live transkribiert", "Docker · Whisper STT")]
    [InlineData("text-to-speech", "Antwort wird vorgelesen", "Docker · ausgewählte Sprachausgabe · GPU 1")]
    [InlineData("image-generation", "Bild wird erstellt", "Windows · stable-diffusion.cpp")]
    [InlineData("video-generation", "Video wird erstellt", "Windows · stable-diffusion.cpp")]
    public void GpuStatusMapsWorkloadsToFooterLabels(
        string workload,
        string expectedName,
        string expectedRuntime)
    {
        var actual = GpuStatusService.DescribeWorkload(workload);

        Assert.Equal(expectedName, actual.DisplayName);
        Assert.Equal(expectedRuntime, actual.Runtime);
    }

    [Fact]
    public async Task RecoveryMarksPersistedActiveAndQueuedLeasesInterrupted()
    {
        using var context = new TestServerContext();
        await using (var connection = await context.Database.OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO gpu_leases(lease_id, workload, state, created_at)
                VALUES('lease-active', 'vision', 'active', $now),
                      ('lease-queued', 'speech', 'queued', $now),
                      ('lease-released', 'llm', 'released', $now);
                """;
            command.Parameters.AddWithValue("$now", Missum.Ai.Server.Core.Data.MissumAiDatabase.FormatTimestamp(DateTimeOffset.UtcNow));
            _ = await command.ExecuteNonQueryAsync();
        }

        using var scheduler = new GpuLeaseScheduler(context.Database, new ServerRuntimeState());
        await scheduler.RecoverInterruptedLeasesAsync();

        await using var verify = await context.Database.OpenConnectionAsync();
        await using var read = verify.CreateCommand();
        read.CommandText = "SELECT lease_id, state FROM gpu_leases ORDER BY lease_id;";
        await using var reader = await read.ExecuteReaderAsync();
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            states[reader.GetString(0)] = reader.GetString(1);
        }
        Assert.Equal("interrupted", states["lease-active"]);
        Assert.Equal("interrupted", states["lease-queued"]);
        Assert.Equal("released", states["lease-released"]);
    }
}
