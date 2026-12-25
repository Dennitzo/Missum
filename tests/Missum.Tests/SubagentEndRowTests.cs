using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>The end of a subagent stands in the main chat the moment it happens, as its own row like its start.</summary>
public sealed class SubagentEndRowTests
{
    private static readonly JsonSerializerOptions Json = MissumAiProtocol.CreateJsonOptions();
    private static readonly DateTimeOffset At = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private const string MainRun = "run-main";

    private static SubagentRunEvent Child(RunState state = RunState.Running, string run = "run-child", string agent = "agent-child",
        string parent = MainRun) => new(parent, run, agent, "Rechner prüfen", "fixture/model", state);

    private static (double, string, object) Text(double at, string text) => (at, RunEventTypes.TextDelta, new TextDeltaEvent(text));
    private static (double, string, object) Started(double at) => (at, RunEventTypes.SubagentStarted, Child());
    private static (double, string, object) Ended(double at, RunState state) => (at, RunEventTypes.SubagentCompleted, Child(state));
    private static (double, string, object) PickedUp(double at) => (at, "subagent.resultConsumed",
        new { parentRunId = MainRun, runId = "run-child", agentId = "agent-child", state = "completed" });
    private static (double, string, object) MainRunCompleted(double at) => (at, RunEventTypes.RunCompleted, new RunCompletedEvent(null, "fixture/model", 10, 5));

    [Fact]
    public async Task TheOpenChatGetsTheRowWhenTheSubagentEndsAndNotOnlyWithThePickupOfItsResult()
    {
        await using var fixture = await Fixture.CreateAsync(Started(1), Text(2, "Ich arbeite weiter."), Ended(10, RunState.Completed),
            PickedUp(300), Text(301, " Das Ergebnis liegt vor."), MainRunCompleted(302));
        await fixture.RunAsync();

        // The delta itself carries the row: without it the open chat would show it only after the whole run.
        var deltas = fixture.Events.Where(item => item.Type == "chat.delta").Select(item => item.Data).ToList();
        var end = deltas.FindIndex(IsEndRow);
        var pickup = deltas.FindIndex(delta => Step(delta).ValueKind == JsonValueKind.Object
            && Output(delta).TryGetProperty("resultDelivered", out var delivered) && delivered.ValueKind == JsonValueKind.True);
        Assert.InRange(end, 0, pickup - 1);
        Assert.Single(deltas, IsEndRow);
        Assert.Equal(1, deltas[end].GetProperty("toolStepOrdinal").GetInt32());
        Assert.Equal(("completed", "Rechner prüfen", "run-child"), (Output(deltas[end]).GetProperty("status").GetString(),
            Output(deltas[end]).GetProperty("title").GetString(), Output(deltas[end]).GetProperty("runId").GetString()));

        var row = Assert.Single(await fixture.EndRowsAsync());
        Assert.Equal(("completed", "Ich arbeite weiter.".Length, "agent-child"), (row.Status, row.ContentOffset, row.AgentId));
        Assert.Equal("Rechner prüfen hat die Arbeit beendet", row.Detail);
        Assert.Equal((At.AddSeconds(10), At.AddSeconds(10)), (row.StartedAt, row.CompletedAt));
        Assert.Equal("Ich arbeite weiter. Das Ergebnis liegt vor.", (await fixture.MessageAsync()).Content);

        static bool IsEndRow(JsonElement delta) => Step(delta).ValueKind == JsonValueKind.Object
            && Step(delta).GetProperty("tool").GetString() == SubagentChatState.CompletionTool;
        static JsonElement Step(JsonElement delta) => delta.GetProperty("toolStep");
        static JsonElement Output(JsonElement delta) => Step(delta).GetProperty("outputJson").GetString() is { } json
            ? JsonDocument.Parse(json).RootElement.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
    }

    [Theory]
    [InlineData(5.2, 8)] // The next word is still to come: above the running section, behind the tool call before it.
    [InlineData(9.0, 25)] // The main agent has finished its text: behind it.
    public async Task ASentenceTheMainAgentIsWritingStaysWhole(double endsAt, int expectedOffset)
    {
        await using var fixture = await Fixture.CreateAsync(Started(1), Text(2, "Vorher. "),
            (3, RunEventTypes.ServerToolStarted, new { tool = "web.search", callId = "search", arguments = new { query = "Rechner" } }),
            (4, RunEventTypes.ServerToolCompleted, new { tool = "web.search", callId = "search", success = true, result = new { } }),
            Text(4.8, "Der Satz "), Text(5, "wird ger"), Ended(endsAt, RunState.Completed), Text(endsAt + .2, "ade geschrieben."), MainRunCompleted(20));
        await fixture.RunAsync();

        var message = await fixture.MessageAsync();
        Assert.Equal("Vorher. Der Satz wird gerade geschrieben.", message.Content);
        Assert.Equal(expectedOffset, Assert.Single(await fixture.EndRowsAsync()).ContentOffset);
        Assert.Equal(["subagent", "web.search", "subagent.completed"], message.ToolSteps!.Select(step => step.Tool));
    }

    [Theory]
    [InlineData(RunState.Failed, "failed", "Rechner prüfen konnte die Arbeit nicht beenden")]
    [InlineData(RunState.Cancelled, "cancelled", "Rechner prüfen wurde abgebrochen")]
    public async Task AFailedOrCancelledSubagentSaysHowItEnded(RunState state, string status, string text)
    {
        await using var fixture = await Fixture.CreateAsync(Started(1), Ended(5, state), Text(6, "Dann ohne ihn."), MainRunCompleted(7));
        await fixture.RunAsync();
        var row = Assert.Single(await fixture.EndRowsAsync());
        Assert.Equal((status, text, 0), (row.Status, row.Detail, row.ContentOffset));
    }

    [Fact]
    public async Task AnInterruptedSubagentThatWorksOnHasOnlyItsRealEndAndAReplayAddsNoSecondRow()
    {
        // A restart of the gateway interrupts the subagent and continues it in the same run.
        await using var fixture = await Fixture.CreateAsync(Started(1), Text(2, "Warte."), Ended(5, RunState.Interrupted),
            (30, RunEventTypes.SubagentUpdated, Child()), Ended(60, RunState.Completed), Text(61, " Fertig."), Ended(62, RunState.Completed),
            PickedUp(63), MainRunCompleted(64));
        await fixture.RunAsync();
        var row = Assert.Single(await fixture.EndRowsAsync());
        Assert.Equal(("completed", "Warte.".Length, At.AddSeconds(60)), (row.Status, row.ContentOffset, row.CompletedAt));
    }

    [Theory]
    [InlineData(RunState.Running, RunEventTypes.RunFailed, "failed")]
    [InlineData(RunState.Running, RunEventTypes.RunCancelled, "cancelled")]
    [InlineData(RunState.Interrupted, RunEventTypes.RunFailed, "interrupted")]
    public async Task AMainRunThatFailsOrIsStoppedEndsItsSubagentToo(RunState last, string mainEnd, string expected)
    {
        await using var fixture = await Fixture.CreateAsync(Started(1), Text(2, "Ich war"),
            last == RunState.Running ? (3, RunEventTypes.SubagentUpdated, Child()) : Ended(3, last),
            (4, mainEnd, mainEnd == RunEventTypes.RunFailed ? new RunFailedEvent("fixture.failed", "Technischer Fehler", false) : new { }));
        await fixture.RunAsync();
        var row = Assert.Single(await fixture.EndRowsAsync());
        Assert.Equal((expected, "Ich war".Length), (row.Status, row.ContentOffset));
        var child = Assert.Single(SubagentChatState.Read([await fixture.MessageAsync()], fixture.Directory));
        Assert.Equal((expected, false), (child.Status, child.IsRunning));
    }

    [Fact]
    public async Task AContinuedMainRunLearnsAndCorrectsHowItsEarlierSubagentsEnded()
    {
        const string earlier = "run-earlier";
        // Stopped with the earlier main run, although it had just finished; the other one's end never arrived.
        var stopped = SubagentChatState.Create(Child(run: "run-stopped", agent: "agent-stopped", parent: earlier), Guid.Empty, At.AddHours(-1))
            .EndWith("cancelled", At.AddMinutes(-50));
        var open = SubagentChatState.Create(Child(run: "run-open", agent: "agent-open", parent: earlier), Guid.Empty, At.AddHours(-1));
        object Known(SubagentChatState child, string state) => new { runId = child.RunId, agentId = child.AgentId, task = child.UserMessage.Content,
            state, isRunning = false };
        await using var fixture = await Fixture.CreateAsync("Erster Teil.", [stopped, open],
            (1, "subagent.continuationState", new { sourceParentRunId = earlier, adoptedFromParentRunId = earlier,
                children = new[] { Known(stopped, "completed"), Known(open, "failed") } }),
            Text(2, " Zweiter Teil."), MainRunCompleted(3));
        await fixture.RunAsync();

        var rows = await fixture.EndRowsAsync();
        Assert.Equal(2, rows.Count);
        // Corrected in its place, not added again.
        var corrected = Assert.Single(rows, row => row.AgentId == stopped.AgentId);
        Assert.Equal(("completed", 6, "Rechner prüfen hat die Arbeit beendet"), (corrected.Status, corrected.ContentOffset, corrected.Detail));
        var learned = Assert.Single(rows, row => row.AgentId == open.AgentId);
        Assert.Equal(("failed", "Erster Teil.".Length), (learned.Status, learned.ContentOffset));
    }

    [Fact]
    public async Task StoppingAPausedRunEndsItsSubagentInTheChatToo()
    {
        await using var fixture = await Fixture.CreateAsync(Started(1), Text(2, "Teil."), (3, RunEventTypes.RunPaused, new { }));
        await fixture.RunAsync();
        Assert.Empty(await fixture.EndRowsAsync());
        Assert.True(await fixture.Service.CancelPausedAsync(fixture.Session, static _ => Task.CompletedTask));

        var message = await fixture.MessageAsync();
        Assert.Equal(MessageStatus.Cancelled, message.Status);
        Assert.Equal(["cancelled", "cancelled"], message.ToolSteps!.Select(step => step.Status));
        Assert.Equal("Teil.".Length, Assert.Single(await fixture.EndRowsAsync()).ContentOffset);
        Assert.Equal("cancelled", Assert.Single(SubagentChatState.Read([message], fixture.Directory)).Status);
    }

    /// <summary>The real assistant service and coordinator, attached to a run whose events the test plays.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<IDisposable> _owned = [];
        private TestEnvironment _environment = null!;
        private AssistantCoordinator _coordinator = null!;
        private IChatRepository _chats = null!;
        private Guid _message;
        internal MissumAiAssistantService Service { get; private set; } = null!;
        internal Guid Session { get; private set; }
        internal string Directory => _environment.Directory;
        internal List<(string Type, JsonElement Data)> Events { get; } = [];

        internal static Task<Fixture> CreateAsync(params (double At, string Type, object Data)[] events) => CreateAsync("", [], events);

        internal static async Task<Fixture> CreateAsync(string content, SubagentChatState[] earlier, params (double At, string Type, object Data)[] events)
        {
            var fixture = new Fixture { _environment = await TestEnvironment.CreateAsync() };
            var environment = fixture._environment;
            var chats = fixture._chats = environment.Get<IChatRepository>();
            var runs = environment.Get<IMissumAiRunRepository>();
            var documents = environment.Get<IDocumentIngestor>();
            fixture.Session = (await chats.CreateSessionAsync("Aufgabe mit Subagent", ChatMode.General)).Id;
            fixture._message = (await chats.AddTurnAsync(fixture.Session, "Prüfe den Rechner")).AssistantMessage.Id;
            foreach (var child in earlier.Select(child => child with { SessionId = fixture.Session,
                UserMessage = child.UserMessage with { SessionId = fixture.Session }, AssistantMessage = child.AssistantMessage with { SessionId = fixture.Session } }))
            {
                await chats.SaveToolStepAsync(fixture._message, new(child.ReceiptId, SubagentChatState.ReceiptTool, child.IsRunning ? "running" : child.Status,
                    child.UserMessage.Content, OutputJson: await child.PersistAsync(environment.Directory), ContentOffset: 0, StartedAt: At.AddHours(-1), UpdatedAt: At.AddHours(-1)));
                if (child.CompletionReceipt(6, At.AddMinutes(-50)) is { } end) await chats.SaveToolStepAsync(fixture._message, end);
            }
            await chats.UpdateMessageAsync(fixture._message, content, MessageStatus.Streaming);
            var now = DateTimeOffset.UtcNow;
            await runs.CreateAsync(new(Guid.NewGuid(), fixture.Session, fixture._message, null, Guid.NewGuid().ToString("N"), MainRun, 0, "running", "fixture/model", null, now, now));
            await environment.Get<ISettingsStore>().SaveAsync(new AppSettings { ActiveSessionId = fixture.Session, SelectedModel = "fixture/model",
                MissumAiServerUrl = "http://127.0.0.1:65000" });
            T Own<T>(T value) where T : IDisposable { fixture._owned.Add(value); return value; }
            var settings = Own(new SettingsCoordinator(environment.Get<ISettingsStore>()));
            await settings.InitializeAsync();
            var connection = Own(new MissumAiConnectionService(settings, NullLogger<MissumAiConnectionService>.Instance, () => new Gateway(events)));
            var microphone = Own(new MicrophoneTranscriptionService(connection, settings, NullLogger<MicrophoneTranscriptionService>.Instance));
            var recent = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
            var attachments = environment.Get<IAssistantAttachmentRepository>();
            var artifacts = environment.Get<IChatArtifactRepository>();
            fixture.Service = Own(new MissumAiAssistantService(connection, chats, attachments, artifacts, runs, environment.Get<IClientToolExecutionRepository>(),
                environment.Get<IBinaryObjectStore>(), documents, new DocumentContextPreparationService(documents), new SessionContextPreparationService(chats),
                new LocalToolBroker(connection, documents, null!, chats), microphone, settings, recent, NullLogger<MissumAiAssistantService>.Instance));
            fixture._coordinator = new AssistantCoordinator(chats, documents, environment.Get<IContextAssembler>(), attachments, artifacts,
                environment.Get<IConversationSnapshotRepository>(), fixture.Service, settings, recent);
            return fixture;
        }

        internal async Task RunAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Service.ResumePendingAsync(update => _coordinator.EmitMissumAiUpdateAsync(update, (type, data, _) =>
            {
                Events.Add((type, JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web)));
                return Task.CompletedTask;
            }, "fixture"), deadline.Token);
        }

        internal async Task<ChatMessage> MessageAsync() => (await _chats.GetMessageAsync(_message))!;

        internal async Task<IReadOnlyList<AssistantToolStep>> EndRowsAsync() =>
            (await MessageAsync()).ToolSteps?.Where(step => step.Tool == SubagentChatState.CompletionTool).ToArray() ?? [];

        public async ValueTask DisposeAsync()
        {
            foreach (var owned in Enumerable.Reverse(_owned)) owned.Dispose();
            await _environment.DisposeAsync();
        }
    }

    private sealed class Gateway(IReadOnlyList<(double At, string Type, object Data)> events) : HttpMessageHandler
    {
        private bool _cancelled;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/capabilities") return Task.FromResult(Response(new { protocolVersion = "1.0" }));
            if (path == $"/v1/runs/{MainRun}/cancel")
            {
                _cancelled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }
            if (path == $"/v1/runs/{MainRun}") return Task.FromResult(Response(new RunSnapshot(MainRun, _cancelled ? RunState.Cancelled : RunState.Running,
                RunMode.General, "fixture/model", null, events.Count, At, At)));
            if (path == $"/v1/runs/{MainRun}/events") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(string.Concat(events.Select((item, index) => "data: " + JsonSerializer.Serialize(new RunEvent(index + 1, MainRun,
                    item.Type, At.AddSeconds(item.At), JsonSerializer.SerializeToElement(item.Data, item.Data.GetType(), Json)), Json) + "\n\n")), Encoding.UTF8, "text/event-stream"),
            });
            throw new InvalidOperationException("Unexpected fixture request: " + request.Method + " " + path);
        }

        private static HttpResponseMessage Response(object value) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json") };
    }
}
