using System.Net;
using System.Diagnostics;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Models;

public sealed partial class ModelRuntimeClient
{
    // Above PREPARATION_DRAIN_SECONDS (30 min) of the native supervisor.
    internal static readonly TimeSpan NativePrefillDrainTimeout = TimeSpan.FromMinutes(35);
    // Matches PREFILL_CHECKPOINT_TOKENS in the native supervisor.
    private const int NativePrefillCheckpointTokens = 65_536;
    // The supervisor owns the physical slot. Older or external runtimes keep
    // using their ordinary chat endpoint without this optional optimization.
    private sealed record NativeCachePrefill(int? CachedTokens, int? EvaluatedTokens, double Milliseconds);

    private async Task<NativeCachePrefill?> PrefillSessionCacheAsync(string model, string sessionKey,
        Dictionary<string, object?> requestBody, int promptTokens, Func<ModelRuntimeProgress, CancellationToken, ValueTask> progress,
        CancellationToken cancellationToken)
    {
        lock (_cacheLock)
            if (!_runtimeCatalog.TryGetValue(model, out var entry) || !entry.ManagedGpuPlacement) return null;

        var endpoint = new UriBuilder(_options.ModelRuntimeUri)
        { Port = _options.ModelRuntimeUri.Port + 1, Path = "/sessions/prefill", Query = "" }.Uri.AbsoluteUri;
        var stopwatch = Stopwatch.StartNew();
        var barrierConfirmed = false;
        try
        {
            using var response = await SendJsonAsync(HttpMethod.Post, endpoint,
                new { model, sessionKey, requestBody, promptTokens, streamProgress = true }, cancellationToken, bufferContent: true).ConfigureAwait(false);
            var result = await ReadNativePrefillResultAsync(response, progress, cancellationToken).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                throw new JsonException("Native prefill response has no status.");
            var value = status.GetString();
            var detail = result.TryGetProperty("detail", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString() : null;
            LogSessionCache(_logger, "prefill", (value ?? "unknown") + (detail is null ? "" : ": " + detail), null);
            if (value == "cancelled") throw new OperationCanceledException("Native prefill was cancelled.", cancellationToken);
            if (value is not ("prepared" or "skipped" or "unavailable"))
                throw new JsonException("Native prefill returned an unknown status.");
            if (value == "unavailable")
            {
                await WaitForPrefillBarrierAsync(model).ConfigureAwait(false);
                barrierConfirmed = true;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var prefillStarted = value == "prepared" || value == "unavailable"
                && result.TryGetProperty("started", out var started) && started.ValueKind == JsonValueKind.True;
            if (prefillStarted)
            {
                static int? Counter(JsonElement root, string name) => root.TryGetProperty(name, out var item)
                    && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) && number >= 0 ? number : null;
                return new(Counter(result, "cachedTokens"), Counter(result, "evaluatedTokens"),
                    stopwatch.Elapsed.TotalMilliseconds);
            }
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            // A supervisor predating the endpoint cannot have started a prefill.
            LogSessionCache(_logger, "prefill", "unsupported", null);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Closing the request is not an acknowledgement that native work
            // stopped. Keep the turn lease until the supervisor drains the slot.
            if (!barrierConfirmed) await WaitForPrefillBarrierAsync(model).ConfigureAwait(false);
            if (exception is OperationCanceledException || cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("Native prefill was cancelled.", exception, cancellationToken);
            LogSessionCache(_logger, "prefill", "unavailable", exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private static async Task<JsonElement> ReadNativePrefillResultAsync(HttpResponseMessage response,
        Func<ModelRuntimeProgress, CancellationToken, ValueTask> progress, CancellationToken cancellationToken)
    {
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
        {
            // Older supervisors ignore the progress flag and return the final JSON as before.
            using var result = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.RootElement.Clone();
        }

        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            using var frame = JsonDocument.Parse(line);
            var root = frame.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out _)) return root.Clone();
            if (ReadPromptProgress(root) is { } measurement)
                await progress(measurement, cancellationToken).ConfigureAwait(false);
        }
        throw new JsonException("Native prefill progress ended without a final status.");
    }

    private static ModelRuntimeProgress? ReadPromptProgress(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty("prompt_progress", out var progress)
            || progress.ValueKind != JsonValueKind.Object || Counter(progress, "processed") is not { } processed)
            return null;

        var total = Counter(progress, "total");
        return new("promptProcessing", PromptProgress: total is > 0 ? Math.Clamp((double)processed / total.Value, 0, 1) : null,
            PromptTokens: total is > 0 ? total : null, ProcessedPromptTokens: processed, CachedPromptTokens: Counter(progress, "cache"));

        static int? Counter(JsonElement root, string name) => root.TryGetProperty(name, out var item)
            && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) && number >= 0 ? number : null;
    }

    private async Task WaitForPrefillBarrierAsync(string model)
    {
        var endpoint = new UriBuilder(_options.ModelRuntimeUri)
        { Port = _options.ModelRuntimeUri.Port + 1, Path = "/sessions/barrier", Query = "" }.Uri.AbsoluteUri;
        // The turn remains locked while cleanup runs, even if the caller has
        // cancelled. Only retry the idle check, never the prefill itself.
        const int maximumAttempts = 3;
        // The supervisor drains a cancelled prefill for up to 30 minutes (PREPARATION_DRAIN_SECONDS): llama stops
        // only after its current batch, which takes minutes on a cold, CPU-offloaded model.
        using var timeout = new CancellationTokenSource(NativePrefillDrainTimeout);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var response = await SendJsonAsync(HttpMethod.Post, endpoint, new { model }, timeout.Token,
                        bufferContent: true).ConfigureAwait(false);
                    using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                        cancellationToken: timeout.Token).ConfigureAwait(false);
                    if (result.RootElement.ValueKind != JsonValueKind.Object
                        || !result.RootElement.TryGetProperty("status", out var status)
                        || status.ValueKind != JsonValueKind.String || status.GetString() != "idle")
                        throw new NativePrefillBarrierException();
                    return;
                }
                catch (Exception exception) when (attempt < maximumAttempts && !timeout.IsCancellationRequested
                    && IsRecoverableProviderTransportFailure(exception))
                {
                    LogSessionCache(_logger, "barrier", "transport_retry", exception);
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            throw new NativePrefillBarrierException(exception);
        }
    }
}

internal sealed class NativePrefillBarrierException(Exception? innerException = null)
    : InvalidOperationException(
        "Nach dem Befüllen des KV-Caches konnte das Gateway keinen freien Modell-Slot bestätigen. "
        + "Prüfe die native Windows-llama-Runtime und setze den Lauf anschließend fort.", innerException);
