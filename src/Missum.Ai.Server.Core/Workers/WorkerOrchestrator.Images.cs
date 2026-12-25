using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Workers;

/// <summary>How far an ordered image is (Step counts the finished steps); <see cref="Describe"/> is the text people and the agent read.</summary>
public sealed record ImageDrawingProgress(string Phase, int Image = 0, int Count = 0, int Step = 0, int Steps = 0)
{
    /// <summary>Another image is drawn first.</summary>
    public static ImageDrawingProgress WaitingForImage { get; } = new("waiting");

    public string Describe() => Phase switch
    {
        "waiting" => "wartet, bis das vorige Bild fertig ist",
        "drawing" => (Count > 1 ? $"Bild {Image} von {Count} · " : "") + $"Schritt {Math.Min(Step + 1, Steps)} von {Steps}",
        _ => "Bildmodell wird geladen",
    };
}

/// <summary>The images that were finished; <paramref name="Stopped"/> when the drawing was ended before its end.</summary>
public sealed record ImageGenerationOutcome(IReadOnlyList<ArtifactDescriptor> Artifacts, bool Stopped);

public sealed partial class WorkerOrchestrator
{
    private static readonly TimeSpan ImagePollInterval = TimeSpan.FromSeconds(2);
    private const int MaximumImageStopAttempts = 15;
    private const int MaximumBusyAttempts = 10;
    private readonly SemaphoreSlim _imageGate = new(1, 1);
    private int _imageRequests;

    /// <summary>
    /// Draws images on the processor. No GPU lease: the models keep answering meanwhile. One request at a time, since a
    /// single image already uses all cores. <paramref name="stop"/> ends the drawing at once instead of throwing.
    /// </summary>
    public async Task<ImageGenerationOutcome> GenerateImagesAsync(
        ImageGenerationRequest request,
        string runId,
        Func<ImageDrawingProgress, Task>? progress = null,
        CancellationToken stop = default)
    {
        Interlocked.Increment(ref _imageRequests);
        var entered = false;
        try
        {
            if (!(entered = _imageGate.Wait(0, CancellationToken.None)))
            {
                if (progress is not null) await progress(ImageDrawingProgress.WaitingForImage).ConfigureAwait(false);
                try { await _imageGate.WaitAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new([], true); }
                entered = true;
            }
            if (stop.IsCancellationRequested) return new([], true);
            using var activity = _serviceActivities?.Begin("image-generation", runId);
            if (await DrawAsync(request, progress, stop).ConfigureAwait(false) is not { } result) return new([], true);
            var artifacts = new List<ArtifactDescriptor>(result.Artifacts.Count);
            foreach (var item in result.Artifacts)
                artifacts.Add(await ImportAsync(item.RelativePath, item.FileName, item.MediaType, item.Metadata,
                    CancellationToken.None).ConfigureAwait(false));
            return new(artifacts, result.Stopped);
        }
        finally
        {
            // The next image in line keeps the loaded model; only the last one frees its memory.
            var last = Interlocked.Decrement(ref _imageRequests) == 0;
            if (entered)
            {
                if (last) await TryReleaseWorkerAsync("image", CancellationToken.None).ConfigureAwait(false);
                _imageGate.Release();
            }
        }
    }

    /// <summary>Null when the worker did not even answer the stop.</summary>
    private async Task<WorkerImageResult?> DrawAsync(ImageGenerationRequest request, Func<ImageDrawingProgress, Task>? progress,
        CancellationToken stop)
    {
        using var abandon = new CancellationTokenSource();
        var drawing = StartDrawingAsync(request, stop, abandon.Token);
        ImageDrawingProgress? shown = null;
        for (var stopAttempts = 0; !drawing.IsCompleted;)
        {
            if (stop.IsCancellationRequested)
            {
                // Repeated, because the first one can arrive before the worker has started the drawing.
                if (++stopAttempts > MaximumImageStopAttempts) { await abandon.CancelAsync().ConfigureAwait(false); break; }
                await _workers.TryCancelImageAsync().ConfigureAwait(false);
                await Task.WhenAny(drawing, Task.Delay(ImagePollInterval, CancellationToken.None)).ConfigureAwait(false);
                continue;
            }
            if (progress is not null && await _workers.TryGetImageProgressAsync().ConfigureAwait(false) is { } current && current != shown)
                await progress(shown = current).ConfigureAwait(false);
            await Task.WhenAny(drawing, Task.Delay(ImagePollInterval, stop)).ConfigureAwait(false);
        }
        try { return await drawing.ConfigureAwait(false); }
        catch (Exception exception) when (stop.IsCancellationRequested
            && exception is OperationCanceledException or HttpRequestException)
        {
            return null;
        }
    }

    private async Task<WorkerImageResult> StartDrawingAsync(ImageGenerationRequest request, CancellationToken stop, CancellationToken abandon)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await _workers.GenerateImageAsync(request, abandon).ConfigureAwait(false); }
            catch (WorkerRequestException exception) when (exception.ErrorCode == "image.worker_busy"
                && attempt < MaximumBusyAttempts && !stop.IsCancellationRequested)
            {
                // Only this gateway orders images, one at a time: the worker still draws for a gateway that was restarted.
                await _workers.TryCancelImageAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1), abandon).ConfigureAwait(false);
            }
        }
    }
}
