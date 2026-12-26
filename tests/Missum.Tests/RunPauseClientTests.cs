using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Missum.Tests;

/// <summary>A prompt of another session takes precedence: the running run pauses and continues afterwards.</summary>
public sealed class RunPauseClientTests
{
    [Fact]
    public async Task APausedRunLetsGoOfItsReaderStaysPausedAndContinuesWhereItStopped()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var updates = new ConcurrentQueue<MissumAiAssistantUpdate>();
        Task Record(MissumAiAssistantUpdate update) { updates.Enqueue(update); return Task.CompletedTask; }

        // The gateway reports the pause: the reader lets go, the message keeps its text and stays open.
        await fixture.UseComputerAsync("run-pause");
        await fixture.Service.ResumePendingAsync(Record, deadline.Token);
        Assert.Equal([fixture.Session], fixture.Service.PausedSessionIds);
        Assert.False(fixture.Service.IsRunning);
        var paused = (await fixture.Chats.GetMessageAsync(fixture.Message, cancellationToken: deadline.Token))!;
        Assert.Equal(MessageStatus.Streaming, paused.Status);
        Assert.Equal("Teil.", paused.Content);
        Assert.Contains(updates, update => update.Status == "Pausiert");
        var record = (await fixture.Runs.GetAsync(fixture.Run, deadline.Token))!;
        Assert.Equal((2L, "paused"), (record.LastEventId, record.State));
        Assert.Empty(await fixture.Runs.ListResumableAsync(deadline.Token));
        Assert.Single(await fixture.Runs.ListPausedAsync(deadline.Token));
        // Its Computer-Use waits with it, so the continuation goes on where it was.
        Assert.Equal("run-pause", fixture.Approvals.ActiveRunFor(fixture.Session));
        fixture.Desktop.Begin(fixture.Session, "run-pause");

        // An ordinary reattach (a new window) leaves it paused.
        await fixture.Service.ResumePendingAsync(Record, deadline.Token);
        Assert.Equal(1, fixture.State.EventRequests);

        // Once the queue is empty it continues after the pause event, without replaying it.
        await fixture.Service.ResumePendingAsync(Record, includePaused: true, deadline.Token);
        Assert.Empty(fixture.Service.PausedSessionIds);
        Assert.Contains("POST /v1/runs/run-pause/resume", fixture.State.Requests);
        Assert.Empty(await fixture.Runs.ListPausedAsync(deadline.Token));
        var completed = (await fixture.Chats.GetMessageAsync(fixture.Message, cancellationToken: deadline.Token))!;
        Assert.Equal(MessageStatus.Completed, completed.Status);
        Assert.Equal("Teil. Rest.", completed.Content);
        Assert.Null(fixture.Approvals.ActiveRunFor(fixture.Session));
    }

    [Fact]
    public async Task StopInTheSessionOfAPausedRunEndsItWithoutContinuing()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await fixture.UseComputerAsync("run-pause");
        await fixture.Service.ResumePendingAsync(static _ => Task.CompletedTask, deadline.Token);
        // The user had also stopped Computer-Use; that counts for this order only.
        fixture.Desktop.Stop(fixture.Session);
        Assert.False(await fixture.Service.CancelPausedAsync(Guid.NewGuid(), static _ => Task.CompletedTask, deadline.Token));
        Assert.True(await fixture.Service.CancelPausedAsync(fixture.Session, static _ => Task.CompletedTask, deadline.Token));
        Assert.Empty(fixture.Service.PausedSessionIds);
        Assert.Contains("POST /v1/runs/run-pause/cancel", fixture.State.Requests);
        Assert.Equal(MessageStatus.Cancelled, (await fixture.Chats.GetMessageAsync(fixture.Message, cancellationToken: deadline.Token))!.Status);
        Assert.Equal("cancelled", (await fixture.Runs.GetAsync(fixture.Run, deadline.Token))!.State);
        Assert.Null(fixture.Approvals.ActiveRunFor(fixture.Session));
        Assert.Throws<UnauthorizedAccessException>(() => fixture.Desktop.Begin(fixture.Session, "run-pause"));
        fixture.Desktop.Begin(fixture.Session, "next order");
        await fixture.Service.ResumePendingAsync(static _ => Task.CompletedTask, includePaused: true, deadline.Token);
        Assert.Equal(1, fixture.State.EventRequests);
    }

    [Fact]
    public async Task OnlyARunOfAnotherSessionIsPaused()
    {
        await using var fixture = await Fixture.CreateAsync();
        // Nothing runs: there is nothing to pause.
        Assert.False(await fixture.Service.RequestPauseForAsync(Guid.NewGuid()));
        Assert.DoesNotContain(fixture.State.Requests, request => request.EndsWith("/pause", StringComparison.Ordinal));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private TestEnvironment _environment = null!;
        private SettingsCoordinator _settings = null!;
        private MissumAiConnectionService _connection = null!;
        internal MissumAiAssistantService Service { get; private set; } = null!;
        internal IChatRepository Chats { get; private set; } = null!;
        internal IMissumAiRunRepository Runs { get; private set; } = null!;
        internal State State { get; } = new();
        internal ComputerActionApprovalService Approvals { get; } = new();
        internal ComputerDesktopBroker Desktop { get; private set; } = null!;
        internal Guid Session { get; private set; }
        internal Guid Message { get; private set; }
        internal Guid Run { get; private set; }

        /// <summary>As after the first Computer-Use step of this run.</summary>
        internal async Task UseComputerAsync(string runId)
        {
            Desktop.Begin(Session, runId);
            await Approvals.ActivateAsync(Session, runId, CancellationToken.None);
        }

        internal static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture { _environment = await TestEnvironment.CreateAsync() };
            var environment = fixture._environment;
            fixture.Chats = environment.Get<IChatRepository>();
            fixture.Runs = environment.Get<IMissumAiRunRepository>();
            var session = await fixture.Chats.CreateSessionAsync("Lange Aufgabe", ChatMode.General);
            var turn = await fixture.Chats.AddTurnAsync(session.Id, "Ursprünglicher Auftrag");
            await fixture.Chats.UpdateMessageAsync(turn.AssistantMessage.Id, string.Empty, MessageStatus.Streaming);
            var now = DateTimeOffset.UtcNow;
            var local = await fixture.Runs.CreateAsync(new(Guid.NewGuid(), session.Id, turn.AssistantMessage.Id, null,
                Guid.NewGuid().ToString("N"), "run-pause", 0, "running", "fixture", null, now, now));
            (fixture.Session, fixture.Message, fixture.Run) = (session.Id, turn.AssistantMessage.Id, local.Id);
            await environment.Get<ISettingsStore>().SaveAsync(new AppSettings { MissumAiServerUrl = "http://127.0.0.1:65000" });
            fixture._settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
            await fixture._settings.InitializeAsync();
            fixture._connection = new MissumAiConnectionService(fixture._settings, NullLogger<MissumAiConnectionService>.Instance,
                () => new Handler(fixture.State));
            var recent = new RecentActivityService(fixture._settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
            fixture.Desktop = new ComputerDesktopBroker(fixture.Approvals, null!, null, null);
            fixture.Service = new MissumAiAssistantService(fixture._connection, fixture.Chats, environment.Get<IAssistantAttachmentRepository>(),
                environment.Get<IChatArtifactRepository>(), fixture.Runs, environment.Get<IClientToolExecutionRepository>(),
                environment.Get<IBinaryObjectStore>(), environment.Get<IDocumentIngestor>(), null!, null!,
                new LocalToolBroker(null!, null!, null!, fixture.Chats, computerDesktop: fixture.Desktop, computerApproval: fixture.Approvals), null!,
                fixture._settings, recent, NullLogger<MissumAiAssistantService>.Instance);
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            Desktop.Dispose();
            _connection.Dispose();
            _settings.Dispose();
            await _environment.DisposeAsync();
        }
    }

    private sealed class State
    {
        private int _eventRequests;
        internal int EventRequests => Volatile.Read(ref _eventRequests);
        internal int NextEventRequest() => Interlocked.Increment(ref _eventRequests);
        internal bool Cancelled { get; set; }
        internal ConcurrentQueue<string> Requests { get; } = new();
    }

    private sealed class Handler(State shared) : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = MissumAiProtocol.CreateJsonOptions();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            shared.Requests.Enqueue(request.Method + " " + path);
            if (path == "/v1/capabilities") return Task.FromResult(Response(new { protocolVersion = "1.0" }));
            if (path == "/v1/runs/run-pause/resume") return Task.FromResult(Response(new RunPauseState("run-pause", "resumed")));
            if (path == "/v1/runs/run-pause/cancel")
            {
                shared.Cancelled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }
            if (path == "/v1/runs/run-pause") return Task.FromResult(Response(new RunSnapshot("run-pause",
                shared.Cancelled ? RunState.Cancelled : RunState.Running, RunMode.General, "fixture", null, 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));
            if (path == "/v1/runs/run-pause/events")
            {
                // First the run writes and is paused; after resuming it continues after the pause event.
                (string Type, object Data)[] events = shared.NextEventRequest() == 1
                    ? [(RunEventTypes.TextDelta, new TextDeltaEvent("Teil.")), (RunEventTypes.RunPaused, new { })]
                    : [(RunEventTypes.RunResumed, new { }), (RunEventTypes.TextDelta, new TextDeltaEvent(" Rest.")),
                        (RunEventTypes.RunCompleted, new RunCompletedEvent(null, "fixture", 20, 5))];
                var first = shared.EventRequests == 1 ? 1 : 3;
                var stream = string.Concat(events.Select((value, index) => "data: " + JsonSerializer.Serialize(new RunEvent(first + index,
                    "run-pause", value.Type, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(value.Data, Json)), Json) + "\n\n"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") });
            }
            throw new InvalidOperationException("Unexpected fixture request: " + request.Method + " " + path);
        }

        private static HttpResponseMessage Response(object value) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json") };
    }
}
