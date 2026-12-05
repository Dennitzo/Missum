using System.Threading.Channels;
using Missum.Ai.Contracts;
using Missum.Core.Chat;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Memory review after the answer. A message that only might contain a lasting rule (a correction,
/// "stattdessen", "du solltest") no longer delays the reply with a model run of its own; it waits
/// here until no chat is running and is then reviewed once. Explicit requests ("merk dir",
/// "vergiss") keep their immediate review, because the reply has to report their result.
/// </summary>
public sealed class UserMemoryDeferredReview(
    IChatRepository chats,
    IUserMemoryStore memories,
    UserMemoryRecognitionService recognition,
    MissumAiConnectionService connection)
{
    private const int MaximumAttempts = 3;
    private static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(15);
    private readonly Channel<(Guid SessionId, Guid MessageId, int Attempt)> _pending =
        Channel.CreateBounded<(Guid, Guid, int)>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });

    public void Enqueue(Guid sessionId, Guid messageId) => _pending.Writer.TryWrite((sessionId, messageId, 0));

    /// <summary>Works off the queue whenever the scheduler is idle; a starting chat interrupts and requeues.</summary>
    public async Task RunAsync(Func<AppSettings> readSettings, IAssistantRunScheduler scheduler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readSettings);
        ArgumentNullException.ThrowIfNull(scheduler);
        while (await _pending.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (!scheduler.Snapshot.IsIdle) await Task.Delay(IdleWait, cancellationToken).ConfigureAwait(false);
            if (!_pending.Reader.TryRead(out var item)) continue;
            if (UserMemoryService.Disabled) continue;

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            void InterruptForChat(object? sender, AssistantRunScheduleChangedEventArgs args)
            {
                if (args.Snapshot.IsIdle) return;
                try { idle.Cancel(); }
                catch (ObjectDisposedException) { /* The review completed while the event was being published. */ }
            }

            scheduler.Changed += InterruptForChat;
            try
            {
                await ReviewAsync(item.SessionId, item.MessageId, readSettings(), idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A chat started; the review waits for the next idle moment.
                if (item.Attempt + 1 < MaximumAttempts) _pending.Writer.TryWrite((item.SessionId, item.MessageId, item.Attempt + 1));
            }
            finally
            {
                scheduler.Changed -= InterruptForChat;
            }
        }
    }

    private async Task ReviewAsync(Guid sessionId, Guid messageId, AppSettings settings, CancellationToken cancellationToken)
    {
        var key = messageId.ToString("D");
        if (await memories.IsMessageProcessedAsync(key, cancellationToken).ConfigureAwait(false)) return;
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var message = await chats.GetMessageAsync(messageId, cancellationToken).ConfigureAwait(false);
        if (session is null || message is null || message.Role != ChatRole.User) return;
        var intent = UserMemoryIntentScanner.Scan(message.Content);
        if (!intent.WorthReviewing) return;

        var modelId = settings.SelectedModel?.Trim();
        if (string.IsNullOrWhiteSpace(modelId)) return;
        var limit = ModelContextSelection.Resolve(settings, modelId, ModelContextProfiles.ResolveMaximum(modelId, "general"));
        using var client = await connection.CreateClientAsync(cancellationToken).ConfigureAwait(false);
        var outcome = await recognition.ObserveAsync(client, session, message, intent, "chat", modelId, cancellationToken, limit)
            .ConfigureAwait(false);
        await recognition.RecordProcessedAsync(message, outcome, cancellationToken).ConfigureAwait(false);
    }
}
