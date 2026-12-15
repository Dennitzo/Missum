using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Missum.Tests;

public sealed class CodingChangesIntegrationTests
{
    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 5)]
    [InlineData(false, 1816)]
    [InlineData(true, 1816)]
    public async Task NativeGitFailureDoesNotAbortStartingOrContinuingTheRun(bool resume, int nativeError)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var storage = Path.Combine(environment.Directory, "changes");
        var events = new ConcurrentQueue<CodingChangesSummary>();
        var failures = new ConcurrentQueue<Exception>();
        var failure = new System.ComponentModel.Win32Exception(nativeError, "Git-Prozessjob nicht verfügbar");
        await using (var monitor = new CodingChangesMonitor(workspace, storage, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            summary => { events.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            // Inject the native initialization failure without changing installed
            // Git or host job permissions. Exercise the actual optional-preflight boundary.
            var initializationError = typeof(CodingChangesMonitor).GetField("_initializationError",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(initializationError);
            initializationError.SetValue(monitor, failure);

            await monitor.StartAsync(resume, CancellationToken.None); await monitor.Baseline;
            await monitor.RefreshAsync();
        }
        Assert.Same(failure, Assert.Single(failures));
        var unavailable = Assert.Single(events);
        Assert.True(unavailable.IsPartial);
        Assert.Empty(unavailable.Files);
        Assert.Contains(failure.Message, unavailable.Notice, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(storage, "git-baseline.json")));
        Assert.False(File.Exists(Path.Combine(storage, "git-capture-started")));
    }

    [Fact]
    public async Task ContinuationHasItsOwnBaselineAndFinishedReceiptDoesNotIncludeLaterWork()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var file = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(file, "before all runs\n");
        var session = Guid.NewGuid(); var message = Guid.NewGuid();
        var firstRun = Guid.NewGuid(); var nextRun = Guid.NewGuid();
        var firstStore = CodingChangesMonitor.RunStorageDirectory(environment.Directory, session, message, firstRun);
        var nextStore = CodingChangesMonitor.RunStorageDirectory(environment.Directory, session, message, nextRun);
        await using (var first = new CodingChangesMonitor(workspace, firstStore, session, message, firstRun,
            _ => Task.CompletedTask, error => throw error))
        {
            await first.StartAsync(false, CancellationToken.None); await first.Baseline;
            await File.WriteAllTextAsync(file, "first run result\n");
        }
        await using (var next = new CodingChangesMonitor(workspace, nextStore, session, message, nextRun,
            _ => Task.CompletedTask, error => throw error))
        {
            await next.StartAsync(false, CancellationToken.None); await next.Baseline;
            Assert.Empty((await CodingChangesMonitor.ReadLatestAsync(nextStore))!.Files);
            await File.WriteAllTextAsync(file, "second run result\n");
        }
        await File.WriteAllTextAsync(file, "unrelated later edit\n");
        var summary = (await CodingChangesMonitor.ReadLatestAsync(nextStore))!;
        var diff = Assert.Single(summary.Files).Diff;
        Assert.Contains("-first run result", diff);
        Assert.Contains("+second run result", diff);
        Assert.DoesNotContain("before all runs", diff);
        Assert.DoesNotContain("unrelated later edit", diff);
        Assert.Equal(nextRun, summary.RunId);
        Assert.Equal(firstRun, (await CodingChangesMonitor.ReadLatestAsync(firstStore))!.RunId);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions TransportJsonOptions = new(JsonSerializerDefaults.Web)
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    [Fact]
    public async Task OversizedLegacySummaryIsRejectedBeforeMaterializationAndRemainsUntouched()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var path = Path.Combine(environment.Directory, "latest.json");
        var summary = new CodingChangesSummary(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            environment.Directory, 1, DateTimeOffset.UtcNow, [], false, null, "git-v1");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(summary, JsonOptions)
            + new string(' ', CodingChangesMonitor.MaximumSnapshotBytes));
        var originalLength = new FileInfo(path).Length;
        Assert.Null(await CodingChangesMonitor.ReadLatestAsync(environment.Directory));
        Assert.Equal(originalLength, new FileInfo(path).Length);
        // A legacy multi-gigabyte cache is size-checked before parsing as well.
        await using (var stream = File.OpenWrite(path)) stream.SetLength(128L * 1024 * 1024);
        Assert.Null(await CodingChangesMonitor.ReadLatestAsync(environment.Directory));
        Assert.Equal(128L * 1024 * 1024, new FileInfo(path).Length);
    }

    [Fact]
    public void StoredAndPublishedSummaryBudgetAccountsForJsonEscaping()
    {
        var files = Enumerable.Range(0, 80).Select(index => new Missum.Core.Coding.CodingWorkspaceFileChange(
            $"file-{index}.txt", 5, 2, new string('\u0001', 16000), false, "modified")).ToArray();
        var summary = new CodingChangesSummary(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Path.GetTempPath(), 1, DateTimeOffset.UtcNow, files, false, null, "git-v1");
        var result = CodingChangesMonitor.LimitSnapshot(summary);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(result, TransportJsonOptions).Length <= CodingChangesMonitor.MaximumSnapshotBytes);
        Assert.True(result.IsPartial);
        Assert.Equal(80, result.Files.Count);
        Assert.Contains(result.Files, file => file.DiffTruncated);
        Assert.All(result.Files, file => { Assert.Equal(5, file.AddedLines); Assert.Equal(2, file.RemovedLines); });
        Assert.NotNull(result.Notice);
    }

    [Fact]
    public async Task CachedIndexLockFailureRecoversFromTheOriginalBaselineWithoutRemovingTheLockOrChangingRunIdentity()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        var session = Guid.NewGuid(); var message = Guid.NewGuid(); var run = Guid.NewGuid();
        var storage = CodingChangesMonitor.StorageDirectory(environment.Directory, session, message);
        using (var tracker = new Missum.Core.Coding.CodingGitChangeTracker(workspace, storage)) await tracker.InitializeAsync();
        var baseline = await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json"));
        var stale = Path.Combine(storage, "git-comparison", "index.lock");
        await File.WriteAllTextAsync(stale, "retain prior lock evidence");
        await File.WriteAllTextAsync(source, "after failed old capture\n");
        var failed = new CodingChangesSummary(session, message, run, workspace, 100, DateTimeOffset.UtcNow,
            [], true, "fatal: git-comparison/index.lock: File exists", "git-v1");
        await File.WriteAllTextAsync(Path.Combine(storage, "latest.json"), JsonSerializer.Serialize(failed, JsonOptions));
        var repaired = await CodingChangesMonitor.RecoverIndexLockAsync(storage, failed);
        Assert.False(repaired.IsPartial, repaired.Notice); Assert.Null(repaired.Notice);
        Assert.Equal(session, repaired.SessionId); Assert.Equal(message, repaired.MessageId); Assert.Equal(run, repaired.RunId);
        Assert.True(repaired.Revision > failed.Revision);
        var change = Assert.Single(repaired.Files);
        Assert.Contains("-original", change.Diff, StringComparison.Ordinal);
        Assert.Contains("+after failed old capture", change.Diff, StringComparison.Ordinal);
        Assert.Equal(baseline, await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json")));
        Assert.Equal("retain prior lock evidence", await File.ReadAllTextAsync(stale));
        Assert.Equal(repaired.Revision, (await CodingChangesMonitor.ReadLatestAsync(storage))!.Revision);
        Assert.Empty(Directory.EnumerateFiles(storage, ".git-index-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryRepairNeverInventsAMissingOrInvalidBaselineOrClearsItsPartialWarning(bool invalidManifest)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var storage = Directory.CreateDirectory(Path.Combine(environment.Directory, "missing-baseline")).FullName;
        var failed = new CodingChangesSummary(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), workspace, 100, DateTimeOffset.UtcNow,
            [], true, "fatal: index.lock: File exists", "git-v1");
        var saved = JsonSerializer.Serialize(failed, JsonOptions);
        await File.WriteAllTextAsync(Path.Combine(storage, "latest.json"), saved);
        var manifest = Path.Combine(storage, "git-baseline.json");
        var invalid = JsonSerializer.Serialize(new { Workspace = workspace, Tree = new string('0', 40) });
        if (invalidManifest) await File.WriteAllTextAsync(manifest, invalid);
        var result = await CodingChangesMonitor.RecoverIndexLockAsync(storage, failed);
        Assert.True(result.IsPartial); Assert.Equal(failed.Notice, result.Notice); Assert.Equal(failed.Revision, result.Revision);
        if (invalidManifest) Assert.Equal(invalid, await File.ReadAllTextAsync(manifest));
        else Assert.False(File.Exists(manifest));
        Assert.False(File.Exists(Path.Combine(storage, "git-capture-started")));
        Assert.False(Directory.Exists(Path.Combine(workspace, ".git")), "a refused repair must not initialize the user's workspace");
        Assert.Equal(saved, await File.ReadAllTextAsync(Path.Combine(storage, "latest.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientReaderLockPreservesTheLastSummaryUntilAnAtomicReplacementCanFinish(bool cancelBlockedRefresh)
    {
        if (!OperatingSystem.IsWindows()) return; // Windows denies rename when a reader omits FileShare.Delete.
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        var storage = CodingChangesMonitor.StorageDirectory(environment.Directory, Guid.NewGuid(), Guid.NewGuid());
        var summaries = new ConcurrentQueue<CodingChangesSummary>();
        var failures = new ConcurrentQueue<Exception>();
        var replacementBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new CodingChangesMonitor(workspace, storage, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            summary => { summaries.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue,
            () => replacementBlocked.TrySetResult());
        await monitor.StartAsync(resume: false, CancellationToken.None); await monitor.Baseline;
        monitor.Cancel(); // Control refresh timing; the final scan remains enabled.
        var initial = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        await File.WriteAllTextAsync(source, "saved after reader release\n");
        using var refreshCancellation = new CancellationTokenSource();
        Task refresh;
        using (var reader = new FileStream(Path.Combine(storage, "latest.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            refresh = monitor.RefreshAsync(refreshCancellation.Token);
            await replacementBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(refresh.IsCompleted, "The old receipt must remain intact while its reader denies replacement.");
            Assert.Equal(initial.Revision, (await CodingChangesMonitor.ReadLatestAsync(storage))!.Revision);
            if (cancelBlockedRefresh)
            {
                await refreshCancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
                Assert.Equal(initial.Revision, (await CodingChangesMonitor.ReadLatestAsync(storage))!.Revision);
                Assert.Empty(Directory.EnumerateFiles(storage, ".latest-*.tmp"));
            }
        }
        if (cancelBlockedRefresh) await monitor.RefreshAsync();
        else await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        var saved = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        Assert.False(saved.IsPartial, saved.Notice);
        Assert.True(saved.Revision > initial.Revision);
        Assert.Contains("+saved after reader release", Assert.Single(saved.Files).Diff, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(storage, ".latest-*.tmp"));
        Assert.Empty(failures);
        Assert.All(summaries, static summary => Assert.False(summary.IsPartial, summary.Notice));
    }

    [Fact]
    public async Task RestartLoadsTheOriginalBaselineAndFinalScanIncludesChangesAfterCancellation()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        var sessionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var storage = CodingChangesMonitor.StorageDirectory(environment.Directory, sessionId, messageId);
        var events = new ConcurrentQueue<CodingChangesSummary>();
        var failures = new ConcurrentQueue<Exception>();
        await using (var monitor = new CodingChangesMonitor(workspace, storage, sessionId, messageId, Guid.NewGuid(),
            summary => { events.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            await monitor.StartAsync(resume: false, CancellationToken.None); await monitor.Baseline;
            Assert.Empty(Assert.Single(events).Files);
            await File.WriteAllTextAsync(source, "intermediate content\n");
            await monitor.RefreshAsync();
        }
        var first = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        Assert.Contains("-original", Assert.Single(first.Files).Diff, StringComparison.Ordinal);

        await using (var resumed = new CodingChangesMonitor(workspace, storage, sessionId, messageId, Guid.NewGuid(),
            summary => { events.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            await resumed.StartAsync(resume: true, CancellationToken.None); await resumed.Baseline;
            resumed.Cancel();
            await File.WriteAllTextAsync(source, "final after cancellation\n");
        }
        var final = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        var change = Assert.Single(final.Files);
        Assert.False(final.IsPartial, final.Notice);
        Assert.Contains("-original", change.Diff, StringComparison.Ordinal);
        Assert.Contains("+final after cancellation", change.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("-intermediate content", change.Diff, StringComparison.Ordinal);
        Assert.True(final.Revision > first.Revision);
        Assert.True(final.Revision < 9_007_199_254_740_991);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task AContinuedRunWithoutABaselineShowsTheChangesSinceItWasContinued()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "already-modified.txt"), "existing work\n");
        var sessionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var storage = CodingChangesMonitor.StorageDirectory(environment.Directory, sessionId, messageId);
        var events = new ConcurrentQueue<CodingChangesSummary>();
        var failures = new ConcurrentQueue<Exception>();
        // The run's first capture was interrupted: it left its marker and a half-written comparison repository.
        Directory.CreateDirectory(Path.Combine(storage, "git-comparison", "objects"));
        await File.WriteAllTextAsync(Path.Combine(storage, "git-capture-started"), workspace);
        await File.WriteAllTextAsync(Path.Combine(storage, "git-comparison", "HEAD"), "kaputt");
        await using (var monitor = new CodingChangesMonitor(workspace, storage, sessionId, messageId, Guid.NewGuid(),
            summary => { events.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            await monitor.StartAsync(resume: true, CancellationToken.None); await monitor.Baseline;
            await File.WriteAllTextAsync(Path.Combine(workspace, "new-after-resume.txt"), "seit dem Fortsetzen\n");
            await monitor.RefreshAsync();
        }
        // The overview works: what changed since the run was continued, and it says so. Work from before stays out.
        Assert.Empty(failures);
        var stored = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        Assert.False(stored.IsPartial, stored.Notice);
        Assert.Contains(Missum.Core.Coding.CodingGitChangeTracker.LateBaselineNotice, stored.Notice, StringComparison.Ordinal);
        Assert.Equal("new-after-resume.txt", Assert.Single(stored.Files).Path);

        // Continued once more, the same baseline is used: the file is still listed, a second one joins it.
        await using (var again = new CodingChangesMonitor(workspace, storage, sessionId, messageId, Guid.NewGuid(),
            summary => { events.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            await again.StartAsync(resume: true, CancellationToken.None); await again.Baseline;
            await File.WriteAllTextAsync(Path.Combine(workspace, "second.txt"), "noch eine\n");
            await again.RefreshAsync();
        }
        Assert.Empty(failures);
        stored = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        Assert.Equal(["new-after-resume.txt", "second.txt"], stored.Files.Select(static file => file.Path).Order());
        Assert.Contains(Missum.Core.Coding.CodingGitChangeTracker.LateBaselineNotice, stored.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PollPublishesActualChangesAndFinalRevertRemovesTheNetChange()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "baseline\n");
        var changed = new TaskCompletionSource<CodingChangesSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new ConcurrentQueue<Exception>();
        var storage = CodingChangesMonitor.StorageDirectory(environment.Directory, Guid.NewGuid(), Guid.NewGuid());
        await using (var monitor = new CodingChangesMonitor(workspace, storage, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            summary => { if (summary.Files.Count > 0) changed.TrySetResult(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            await monitor.StartAsync(resume: false, CancellationToken.None); await monitor.Baseline;
            await File.WriteAllTextAsync(source, "real periodic modification\n");
            var live = await changed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("+real periodic modification", Assert.Single(live.Files).Diff, StringComparison.Ordinal);
            monitor.Cancel();
            await File.WriteAllTextAsync(source, "baseline\n");
        }
        Assert.Empty((await CodingChangesMonitor.ReadLatestAsync(storage))!.Files);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task SnapshotReloadsTheLastCodingSummaryAndBridgePublishesTheSameMessageBinding()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Changes persistence", ChatMode.Coding);
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace, activateCoding: true);
        var turn = await chats.AddTurnAsync(session.Id, "Modify a file");
        var runs = environment.Get<IMissumAiRunRepository>();
        var run = await runs.BeginAttemptAsync(new(Guid.NewGuid(), session.Id, turn.AssistantMessage.Id, null,
            "changes-snapshot", null, 0, "queued", null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, WorkspacePath: workspace));
        var storage = CodingChangesMonitor.RunStorageDirectory(environment.Directory, session.Id, turn.AssistantMessage.Id, run.Id);
        await using (var monitor = new CodingChangesMonitor(workspace, storage, session.Id, turn.AssistantMessage.Id, run.Id,
            _ => Task.CompletedTask, exception => throw new InvalidOperationException("Unexpected tracker error", exception)))
        {
            await monitor.StartAsync(resume: false, CancellationToken.None); await monitor.Baseline;
            await File.WriteAllTextAsync(Path.Combine(workspace, "added.txt"), "new file\n");
        }
        await chats.UpdateMessageAsync(turn.AssistantMessage.Id, "Created the file.", MessageStatus.Completed);
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        await settings.UpdateAsync(current => current with { ActiveSessionId = session.Id });
        Assert.Equal(Path.GetFullPath(environment.Directory), settings.DataDirectory);
        using var service = new MissumAiAssistantService(null!, chats, null!, null!, runs, null!, null!, null!, null!, null!,
            null!, null!, settings, null!, NullLogger<MissumAiAssistantService>.Instance);
        var activity = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(),
            environment.Get<IContextAssembler>(), environment.Get<IAssistantAttachmentRepository>(),
            environment.Get<IChatArtifactRepository>(), environment.Get<IConversationSnapshotRepository>(), service, settings, activity);

        var snapshot = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), JsonSerializerOptions.Web);
        var summary = snapshot.GetProperty("changesSummary");
        Assert.Equal(turn.AssistantMessage.Id, summary.GetProperty("messageId").GetGuid());
        Assert.Equal(workspace, summary.GetProperty("workspacePath").GetString());
        Assert.Equal("added.txt", Assert.Single(summary.GetProperty("files").EnumerateArray()).GetProperty("path").GetString());
        var stored = (await CodingChangesMonitor.ReadLatestAsync(storage))!;
        var emitted = new List<(string Type, JsonElement Payload)>();
        await coordinator.EmitMissumAiUpdateAsync(new(MissumAiAssistantUpdateKind.FileChangesChanged, turn.AssistantMessage, ChangesSummary: stored),
            (type, payload, _) =>
            {
                // AssistantPage forwards this type directly to PostAsync. Its host
                // allowlist must admit the live event, not only the JS bridge.
                Assert.True(AssistantProtocol.IsOutgoingTypeAllowed(type), "The native WebView bridge rejected the live change summary.");
                emitted.Add((type, JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web)));
                return Task.CompletedTask;
            }, "changes-test");
        var bridgeEvent = Assert.Single(emitted);
        Assert.Equal("coding.changes", bridgeEvent.Type);
        Assert.Equal(summary.GetProperty("revision").GetInt64(), bridgeEvent.Payload.GetProperty("revision").GetInt64());
        Assert.Equal(session.Id, bridgeEvent.Payload.GetProperty("sessionId").GetGuid());
        Assert.False(AssistantProtocol.IsIncomingTypeAllowed("coding.changes"));
        Assert.False(AssistantProtocol.IsOutgoingTypeAllowed("coding.changes.untrusted"));
        await chats.AddTurnAsync(session.Id, "A later message without a Coding run");
        var nextSnapshot = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), JsonSerializerOptions.Web);
        Assert.Equal(JsonValueKind.Null, nextSnapshot.GetProperty("changesSummary").ValueKind);
    }

    [Fact]
    public async Task UnavailableCacheProducesAPartialNoticeWithoutBlockingTheRunOrPollingAnUninitializedTracker()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "source.txt"), "unchanged source\n");
        var blockedCache = Path.Combine(environment.Directory, "blocked-cache");
        await File.WriteAllTextAsync(blockedCache, "a file occupies the intended cache directory");
        var events = new ConcurrentQueue<CodingChangesSummary>();
        var failures = new ConcurrentQueue<Exception>();
        await using (var monitor = new CodingChangesMonitor(workspace, blockedCache, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            summary => { events.Enqueue(summary); return Task.CompletedTask; }, failures.Enqueue))
        {
            await monitor.StartAsync(resume: false, CancellationToken.None); await monitor.Baseline;
            var failedOverview = Assert.Single(events);
            Assert.True(failedOverview.IsPartial);
            Assert.False(string.IsNullOrWhiteSpace(failedOverview.Notice));
            Assert.Empty(failedOverview.Files);
            await monitor.RefreshAsync();
            Assert.Single(events);
        }
        Assert.Single(events);
        Assert.NotEmpty(failures);
        Assert.Equal("unchanged source\n", await File.ReadAllTextAsync(Path.Combine(workspace, "source.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyActuallyDeletedSessionsLoseTheirChangesCache(bool bulkDelete)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var retained = await chats.CreateSessionAsync("Coding retained", ChatMode.Coding);
        var target = await chats.CreateSessionAsync("Delete target", ChatMode.General);
        var other = await chats.CreateSessionAsync("Other General session", ChatMode.General);
        var retainedStorage = CodingChangesMonitor.StorageDirectory(environment.Directory, retained.Id, Guid.NewGuid());
        var targetStorage = CodingChangesMonitor.StorageDirectory(environment.Directory, target.Id, Guid.NewGuid());
        var otherStorage = CodingChangesMonitor.StorageDirectory(environment.Directory, other.Id, Guid.NewGuid());
        foreach (var storage in new[] { retainedStorage, targetStorage, otherStorage })
        {
            Directory.CreateDirectory(Path.Combine(storage, "blobs"));
            await File.WriteAllTextAsync(Path.Combine(storage, "baseline.json"), "fixture baseline");
            await File.WriteAllTextAsync(Path.Combine(storage, "blobs", "fixture"), "original fixture bytes");
        }
        var unrelated = Path.Combine(environment.Directory, "Cache", "unrelated.txt");
        await File.WriteAllTextAsync(unrelated, "retain unrelated cache");
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        await settings.UpdateAsync(current => current with
        {
            SelectedChatMode = ChatMode.General,
            ActiveGeneralSessionId = target.Id,
            ActiveCodingSessionId = retained.Id,
            ActiveSessionId = target.Id,
        });
        var activity = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(),
            environment.Get<IContextAssembler>(), environment.Get<IAssistantAttachmentRepository>(),
            environment.Get<IChatArtifactRepository>(), environment.Get<IConversationSnapshotRepository>(), null, settings, activity);

        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, bulkDelete ? "session.clear" : "session.delete",
            "cache-lifecycle", JsonSerializer.SerializeToElement(new { sessionId = target.Id })), (_, _, _) => Task.CompletedTask);

        Assert.Null(await chats.GetSessionAsync(target.Id));
        Assert.False(Directory.Exists(Path.GetDirectoryName(targetStorage)));
        Assert.Equal(ChatMode.Coding, (await chats.GetSessionAsync(retained.Id))!.ChatMode);
        Assert.Equal("fixture baseline", await File.ReadAllTextAsync(Path.Combine(retainedStorage, "baseline.json")));
        Assert.Equal("original fixture bytes", await File.ReadAllTextAsync(Path.Combine(retainedStorage, "blobs", "fixture")));
        Assert.Equal(!bulkDelete, await chats.GetSessionAsync(other.Id) is not null);
        Assert.Equal(!bulkDelete, Directory.Exists(otherStorage));
        Assert.Equal("retain unrelated cache", await File.ReadAllTextAsync(unrelated));
        await CodingChangesMonitor.DeleteSessionStorageAsync(environment.Directory, target.Id); // Repeated cleanup is harmless.
    }
}
