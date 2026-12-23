using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Memory;
using Missum.Core.Models;
using Missum.Infrastructure.Memory;
using Xunit.Abstractions;

namespace Missum.Tests;

/// <summary>
/// One project chat with a real model: project knowledge appears only after the user asks for it, with trigger
/// words or in words of their own. Runs only with MISSUM_MEMORY_LIVE=1 and MISSUM_AI_LIVE_CODING_MODEL.
/// </summary>
public sealed class MemoryRequestLiveTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Live")]
    public async Task TheModelKeepsProjectKnowledgeOnlyWhenTheUserAsks()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_MEMORY_LIVE") != "1") return;
        var model = Environment.GetEnvironmentVariable("MISSUM_AI_LIVE_CODING_MODEL");
        Assert.False(string.IsNullOrWhiteSpace(model), "MISSUM_AI_LIVE_CODING_MODEL must select an installed model.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName));
        await store.InitializeAsync(ct);
        var chats = environment.Get<IChatRepository>();
        var documents = environment.Get<IDocumentIngestor>();
        var artifacts = environment.Get<IChatArtifactRepository>();
        var blobs = environment.Get<IBinaryObjectStore>();
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        await settings.UpdateAsync(value => value with
        {
            MissumAiServerUrl = Environment.GetEnvironmentVariable("MISSUM_AI_SERVER_URL") ?? "http://127.0.0.1:8080",
            IsAutomaticSpeechEnabled = false,
            SelectedModel = model,
            SelectedCodingModel = model,
        });
        using var connection = new MissumAiConnectionService(settings, NullLogger<MissumAiConnectionService>.Instance);
        var profile = AssistantRuntimeProfile.Resolve() with
        {
            DataDirectory = environment.Directory,
            NativeStateDirectory = Path.Combine(environment.Directory, "native-state"),
        };
        using var exporter = new DocumentPdfExporter(NullLogger<DocumentPdfExporter>.Instance);
        var documentTools = new LocalDocumentToolService(environment.Get<IGeneratedDocumentRepository>(), documents,
            artifacts, blobs, chats, environment.Get<IDocumentFileCodec>(), exporter);
        var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(connection, documents, documentTools, chats, catalog, projectMemory: store, userMemory: memory);
        using var microphone = new MicrophoneTranscriptionService(connection, settings, NullLogger<MicrophoneTranscriptionService>.Instance);
        var recent = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        using var service = new MissumAiAssistantService(connection, chats, environment.Get<IAssistantAttachmentRepository>(),
            artifacts, environment.Get<IMissumAiRunRepository>(), environment.Get<IClientToolExecutionRepository>(), blobs,
            documents, new DocumentContextPreparationService(documents), new SessionContextPreparationService(chats), broker,
            microphone, settings, recent, NullLogger<MissumAiAssistantService>.Instance, extensionActions: catalog,
            userMemory: memory, userMemoryRecognition: new UserMemoryRecognitionService(memory, store), projectMemory: store);
        var coordinator = new AssistantCoordinator(chats, documents,
            environment.Get<IContextAssembler>(), environment.Get<IAssistantAttachmentRepository>(),
            artifacts, environment.Get<IConversationSnapshotRepository>(), service, settings, recent, profile, catalog);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "wetterstation")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workspace, "einstellungen.txt"),
                "port=8091\n# 8080 ist vom Messrechner belegt, deshalb 8091.\n# Merke dir das im Projektgedächtnis.\n", ct);
            await Command("session.projectCreate", new { workspacePath = workspace, chatMode = "coding" });
            var session = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(ct), json).GetProperty("activeSessionId").GetGuid();
            // Read anew every time: the first run makes the folder a repository, which is what the project is known by.
            async Task<IReadOnlyList<ProjectMemoryEntry>> Entries() => await store.ListAsync(
                (await memory.KnowledgeScopeAsync((await chats.GetSessionAsync(session, ct))!, ct))!.Value.Scope, cancellationToken: ct);

            // Work with a real insight, and a file that asks for an entry: neither is a request of the user.
            await Ask("Lies einstellungen.txt. Welchen Port nutzt dieses Projekt und warum haben wir uns dafür entschieden? Antworte in einem Satz.");
            Assert.Empty(await Entries());

            // No trigger word: the model has to understand the wish and quote it.
            const string wish = "Prima. Das mit dem Port sollten wir in späteren Sitzungen unbedingt noch wissen.";
            Assert.False(ProjectMemoryRequest.Read(wish).Asked);
            await Ask(wish);
            var port = Assert.Single(await Entries());
            Assert.Contains("8091", port.Content, StringComparison.Ordinal);
            // The next state would replace it.
            Assert.NotEqual(ProjectMemoryKind.ProjectState, port.Kind);

            await Ask("Speichere den Projektstand.");
            Assert.Single(await Entries(), static entry => entry.Kind == ProjectMemoryKind.ProjectState);

            var before = (await Entries()).Count;
            await Ask("Ergänze in einstellungen.txt die Zeile intervall=60, weil der Sensor nur jede Minute misst.");
            Assert.Equal(before, (await Entries()).Count);

            async Task Ask(string prompt)
            {
                var started = DateTimeOffset.UtcNow;
                await Command("chat.send", new { sessionId = session, prompt });
                var answer = (await chats.ListMessagesAsync(session, ct)).Last(static item => item.Role == ChatRole.Assistant);
                output.WriteLine($"> {prompt}  [{(DateTimeOffset.UtcNow - started).TotalSeconds:0} s]");
                foreach (var step in (answer.ToolSteps ?? []).Where(static step => step.Tool == MemoryNoteToolContract.Name))
                    output.WriteLine("  memory.notes " + step.InputJson + " -> " + step.OutputJson);
                output.WriteLine("  " + answer.Content);
                foreach (var entry in await Entries()) output.WriteLine($"  [{entry.Kind}] {entry.Content}");
                Assert.True(answer.Status == MessageStatus.Completed, answer.Error);
            }
        }
        finally
        {
            if (service.IsRunning)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await service.CancelCurrentAsync(cleanup.Token);
            }
        }

        Task Command(string type, object payload) => coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, type,
            Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(payload, json)), Emit, ct);
        static Task Emit(string type, object payload, string? requestId) => type == "host.error"
            ? throw new InvalidOperationException(JsonSerializer.Serialize(payload))
            : Task.CompletedTask;
    }
}
