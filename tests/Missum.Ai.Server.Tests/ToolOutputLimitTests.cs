using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Missum.Ai.Server.Tests;

/// <summary>
/// A single streamed tool call must not grow without bound. In a Blender test with Qwen4 one
/// scene.edit call kept growing for more than 58,000 tokens and never closed; nothing stopped it
/// before the remaining context was spent.
/// </summary>
public sealed class ToolOutputLimitTests
{
    private static readonly Dictionary<string, string> NoTools = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions NativeJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] RequiredSteps = ["steps"];

    [Fact]
    public async Task OversizedToolCallIsStoppedWhileTheProviderIsStillGenerating()
    {
        await using var stream = new BlockingTailStream(ToolDelta(0, "blender_scene_edit", "{\"steps\":[{\"op\":\"object.create\",\"name\":\"")
            + RunawayArguments(ModelRuntimeClient.MaximumToolArgumentCharacters + 1));
        using var response = EventStream(stream);
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var failure = await Assert.ThrowsAnyAsync<IOException>(() => ModelRuntimeClient.ParseStreamingChatResponseAsync(
            response, NoTools, null, false, 1, Stopwatch.StartNew(), ceiling.Token));

        Assert.Contains("tool_arguments_limit", failure.Message, StringComparison.Ordinal);
        // The guard fired, not the test deadline, and the connection to llama.cpp was closed.
        Assert.False(ceiling.IsCancellationRequested);
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public async Task LargestDeclaredArgumentStillFitsBelowTheLimit()
    {
        // coding.write allows 65,536 characters of content; code needs escaping for quotes and line breaks.
        var line = "var label = \"Kiste\"; // \"Maße\"\n";
        var content = string.Concat(Enumerable.Repeat(line, 65_536 / line.Length + 1))[..65_536];
        var arguments = JsonSerializer.Serialize(new { path = "src/Kiste.cs", content }, NativeJson);
        Assert.InRange(arguments.Length, 70_000, ModelRuntimeClient.MaximumToolArgumentCharacters);
        var frames = new StringBuilder(ToolDelta(0, "coding_write", ""));
        foreach (var part in arguments.Chunk(4096)) frames.Append(ToolDelta(0, null, new string(part)));
        frames.Append(Finish("tool_calls")).Append("data: [DONE]\n\n");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(frames.ToString(), Encoding.UTF8, "text/event-stream") };

        var result = await ModelRuntimeClient.ParseStreamingChatResponseAsync(
            response, NoTools, null, false, 1, Stopwatch.StartNew(), CancellationToken.None);

        var call = Assert.Single(result.ToolCalls);
        Assert.Equal(content, call.Arguments.GetProperty("content").GetString());
    }

    [Fact]
    public async Task MoreToolCallsThanAllowedStopTheStreamEarly()
    {
        await using var stream = new BlockingTailStream(ToolDelta(0, "blender_status", "{}")
            + ToolDelta(1, "blender_status", "{}"));
        using var response = EventStream(stream);
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var failure = await Assert.ThrowsAnyAsync<IOException>(() => ModelRuntimeClient.ParseStreamingChatResponseAsync(
            response, NoTools, null, false, 1, Stopwatch.StartNew(), ceiling.Token));

        Assert.Contains("tool_call_count_limit", failure.Message, StringComparison.Ordinal);
        Assert.False(ceiling.IsCancellationRequested);
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public async Task OversizedCallIsRetriedWithACompactnessHintAndThenSucceeds()
    {
        var handler = new LimitHandler(runawayAttempts: 1);
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        var progress = new List<ModelRuntimeProgress>();

        var result = await client.CompleteChatAsync(LimitHandler.ModelId, [new("user", "Baue die Kiste.")],
            [SceneEdit()], modelRole: "coding", requireToolCall: true,
            nativeProgress: (value, _) => { progress.Add(value); return ValueTask.CompletedTask; });

        Assert.Equal(2, handler.ChatBodies.Count);
        Assert.Equal("blender.scene.edit", Assert.Single(result.ToolCalls).Name);
        Assert.DoesNotContain("131.072", handler.ChatBodies[0], StringComparison.Ordinal);
        Assert.Contains("131.072 Zeichen", handler.ChatBodies[1], StringComparison.Ordinal);
        Assert.Contains("blender.scene.edit", handler.ChatBodies[1], StringComparison.Ordinal);
        var retry = Assert.Single(progress, value => value.State == "generationRetry");
        Assert.Equal("tool_arguments_limit", retry.FailureKind);
        Assert.Equal("blender.scene.edit", retry.ToolName);
        Assert.True(retry.ArgumentCharacters > ModelRuntimeClient.MaximumToolArgumentCharacters);
    }

    [Fact]
    public async Task RepeatedOversizedCallsEndWithAClearRetryableFailureInsteadOfATransportRetry()
    {
        var handler = new LimitHandler(runawayAttempts: int.MaxValue);
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);

        var failure = await Assert.ThrowsAsync<ModelGenerationTerminatedException>(() => client.CompleteChatAsync(
            LimitHandler.ModelId, [new("user", "Baue die Kiste.")], [SceneEdit()], modelRole: "coding", requireToolCall: true));

        Assert.Equal("tool_output_limit", failure.ProviderCode);
        Assert.Equal(3, handler.ChatBodies.Count);
        // Not a provider outage: it must not turn into an unlimited durable retry of the run.
        Assert.False(ModelRuntimeClient.IsRecoverableProviderTransportFailure(failure.InnerException!));
        Assert.Contains("131.072", RunProcessor.ToolOutputLimitFailureMessage, StringComparison.Ordinal);
        Assert.Contains("erneut gestartet", RunProcessor.ToolOutputLimitFailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void RepairHintsNameTheLimitThatWasHit()
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["messages"] = new object[] { new { role = "user", content = "Baue die Kiste." } },
            ["parallel_tool_calls"] = true,
        };

        var oversized = JsonSerializer.Serialize(ModelRuntimeClient.CreateToolProtocolRepairBody(body, "blender.scene.edit", "tool_arguments_limit"));
        var tooMany = JsonSerializer.Serialize(ModelRuntimeClient.CreateToolProtocolRepairBody(body, "blender.status", "tool_call_count_limit"));
        var broken = JsonSerializer.Serialize(ModelRuntimeClient.CreateToolProtocolRepairBody(body, "blender.status"));

        Assert.Contains("131.072 Zeichen", oversized, StringComparison.Ordinal);
        Assert.Contains("mehr als 120 Toolaufrufe", tooMany, StringComparison.Ordinal);
        Assert.Contains("vor einem vollst", broken, StringComparison.Ordinal);
    }

    private static LmToolDefinition SceneEdit() => new("blender.scene.edit", "Szene bearbeiten",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { steps = new { type = "array", items = new { type = "object" } } },
            required = RequiredSteps,
        }));

    private static ModelRuntimeClient CreateClient(HttpClient http) => new(http,
        Options.Create(new MissumAiServerOptions { ModelRuntimeUri = new Uri("http://native.test:8081") }), NullLogger<ModelRuntimeClient>.Instance);

    private static HttpResponseMessage EventStream(Stream stream)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new("text/event-stream");
        return response;
    }

    private static string RunawayArguments(int characters)
    {
        var frames = new StringBuilder();
        var fragment = string.Concat(Enumerable.Repeat("Kiste ", 700));
        for (var written = 0; written < characters; written += fragment.Length) frames.Append(ToolDelta(0, null, fragment));
        return frames.ToString();
    }

    private static string ToolDelta(int index, string? name, string arguments) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                delta = new
                {
                    tool_calls = new[]
                    {
                        name is null
                            ? (object)new { index, function = new { arguments } }
                            : new { index, id = $"call-{index}", type = "function", function = new { name, arguments } },
                    },
                },
            },
        },
    }, NativeJson) + "\n\n";

    private static string Finish(string reason) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { }, finish_reason = reason } } }) + "\n\n";

    private sealed class LimitHandler(int runawayAttempts) : HttpMessageHandler
    {
        internal const string ModelId = "coding/Qwen4-35B-A3B~limit-test";
        public List<string> ChatBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/sessions/", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
            if (path == "/v1/models") return Json(new { data = new[] { new { id = ModelId, status = new { value = "loaded" } } } });
            if (path == "/props") return Json(new { default_generation_settings = new { n_ctx = 32_768 } });
            if (path == "/v1/chat/completions/input_tokens") return Json(new { input_tokens = 100 });
            Assert.Equal("/v1/chat/completions", path);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ChatBodies.Add(body);
            using var document = JsonDocument.Parse(body);
            var tool = document.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString()!;
            var frames = ChatBodies.Count <= runawayAttempts
                ? ToolDelta(0, tool, "{\"steps\":[{\"op\":\"object.create\",\"name\":\"")
                    + RunawayArguments(ModelRuntimeClient.MaximumToolArgumentCharacters + 1)
                : ToolDelta(0, tool, "{\"steps\":[{\"op\":\"object.create\",\"name\":\"Kiste\"}]}")
                    + Finish("tool_calls") + "data: [DONE]\n\n";
            return new(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private sealed class BlockingTailStream(string prefix) : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(prefix);
        private int _offset;
        public bool WasDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _prefix.Length)
            {
                var count = Math.Min(buffer.Length, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
    }
}
