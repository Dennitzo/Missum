using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Missum.Ai.Server.Tests;

/// <summary>How the native stream parser reports reasoning and honors cancellation (no reasoning watchdog).</summary>
public sealed class ReasoningLoopRuntimeTests
{
    private static readonly Dictionary<string, string> NoTools = new(StringComparer.Ordinal);

    [Fact]
    public async Task NewPrivateReasoningAfterVisibleTextReportsItsFirstFragmentBeforeProviderContinues()
    {
        await using var stream = new BlockingTailStream(SseDelta(new { reasoning_content = "Erster Gedanke." })
            + SseDelta(new { content = "Das Zwischenergebnis ist vollständig." })
            + SseDelta(new { reasoning_content = "Nächster Gedanke." }));
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new("text/event-stream");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var secondReasoning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parsing = ModelRuntimeClient.ParseStreamingChatResponseAsync(response, NoTools, (value, _) =>
        {
            if (value.ReasoningDelta == "Nächster Gedanke.") secondReasoning.TrySetResult();
            return ValueTask.CompletedTask;
        }, false, 1, Stopwatch.StartNew(), stop.Token);
        try
        {
            await secondReasoning.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(parsing.IsCompleted);
        }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parsing);
    }

    [Theory]
    [InlineData("application/json", "{\"choices\":[")]
    [InlineData("text/event-stream", "")]
    public async Task MissingReasoningTelemetryStillHonorsNativeRequestCancellation(string contentType, string prefix)
    {
        await using var stream = new BlockingTailStream(prefix);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new(contentType);
        using var idleDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModelRuntimeClient.ParseStreamingChatResponseAsync(
            response, NoTools, null, false, 1, Stopwatch.StartNew(), idleDeadline.Token));
        Assert.True(stream.WasDisposed);
    }

    private static string SseDelta(object delta) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta } } }) + "\n\n";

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
