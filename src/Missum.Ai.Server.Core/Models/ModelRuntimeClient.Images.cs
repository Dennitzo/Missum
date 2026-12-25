using System.Net.Http;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Models;

/// <summary>
/// Where the next image is drawn: "parallel" on a GPU without the main model, otherwise "sequential" while the main
/// agent waits, after unloading the language models when <paramref name="NeedsUnload"/> says the memory is too small.
/// <paramref name="ReleaseCopy"/> names the idle subagent copy that has to make room first.
/// </summary>
public sealed record ImagePlan(string ModelId, string DisplayName, string Mode, int GpuIndex, bool NeedsUnload, string? ReleaseCopy);

public sealed record DrawnImage(int Seed, byte[] Data);

/// <summary>The native supervisor refused or failed an image order; <see cref="Code"/> starts its message.</summary>
public sealed class ImageRuntimeException(string detail) : InvalidOperationException(detail)
{
    public string Code { get; } = detail.StartsWith("image.", StringComparison.Ordinal)
        ? detail.Split([':', ' '], 2)[0] : "image.generation_failed";
}

public sealed partial class ModelRuntimeClient
{
    private string ImageControlUri(string path) => new UriBuilder(_options.ModelRuntimeUri)
        { Port = _options.ModelRuntimeUri.Port + 1, Path = path, Query = "" }.Uri.AbsoluteUri;

    public async Task<IReadOnlyList<ImageModelStatus>> GetImageModelsAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var json = await PostImageControlAsync("/images/models", new { }, timeout.Token).ConfigureAwait(false);
            return json.RootElement.GetProperty("models").EnumerateArray().Select(static item => new ImageModelStatus(
                item.GetProperty("id").GetString()!, item.GetProperty("displayName").GetString()!,
                item.GetProperty("missing").EnumerateArray().Select(static name => name.GetString()!).ToArray())).ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or KeyNotFoundException
            or ImageRuntimeException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    public async Task<ImagePlan> PlanImageAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        using var json = await PostImageControlAsync("/images/plan", new { model = modelId }, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        return new(root.GetProperty("modelId").GetString()!, root.GetProperty("displayName").GetString()!,
            root.GetProperty("mode").GetString()!, root.GetProperty("gpuIndex").GetInt32(),
            root.GetProperty("needsUnload").GetBoolean(), root.TryGetProperty("releaseCopy", out var copy) ? copy.GetString() : null);
    }

    /// <summary>
    /// Draws on the planned GPU, from the <paramref name="references"/> when the order changes existing pictures.
    /// Cancelling closes the request, which ends the drawing process at once.
    /// </summary>
    public async Task<IReadOnlyList<DrawnImage>> GenerateImagesAsync(ImagePlan plan, string prompt, int width, int height,
        int? seed, int count, Func<string, int, int, int, int, Task>? progress = null, IReadOnlyList<byte[]>? references = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var response = await SendJsonAsync(HttpMethod.Post, ImageControlUri("/images/generate"),
            new { model = plan.ModelId, prompt, width, height, seed, count, gpuIndex = plan.GpuIndex, references = references ?? [] }, cancellationToken,
            bufferContent: true).ConfigureAwait(false);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new ImageRuntimeException(error.GetString() ?? "");
            if (root.TryGetProperty("result", out var result))
                return result.GetProperty("images").EnumerateArray().Select(static image =>
                    new DrawnImage(image.GetProperty("seed").GetInt32(), image.GetProperty("data").GetBytesFromBase64())).ToArray();
            if (progress is not null && root.TryGetProperty("progress", out var state))
                await progress(state.GetProperty("phase").GetString()!, Number(state, "image"), Number(state, "count"),
                    Number(state, "step"), Number(state, "steps")).ConfigureAwait(false);
        }
        throw new HttpRequestException("Die Bildlaufzeit hat die Verbindung ohne Ergebnis geschlossen.");

        static int Number(JsonElement value, string name) => value.TryGetProperty(name, out var number) ? number.GetInt32() : 0;
    }

    /// <summary>
    /// Frees the GPU 1 copy of a main model (named by either id) when no subagent needs it any more. <paramref name="stillIdle"/> is asked
    /// again after the running turn of the copy, so a subagent that arrived meanwhile keeps it.
    /// </summary>
    public async Task ReleaseSubagentModelAsync(string modelId, Func<bool>? stillIdle = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var copy = modelId.EndsWith("@subagent", StringComparison.Ordinal) ? modelId : modelId + "@subagent";
        var turnLease = await AcquireTurnAsync(copy, cancellationToken).ConfigureAwait(false);
        try
        {
            if (stillIdle?.Invoke() == false) return;
            using var json = await PostImageControlAsync("/agents/release", new { model = copy[..^"@subagent".Length] }, cancellationToken).ConfigureAwait(false);
            InvalidateStatus();
        }
        finally { turnLease.Release(); }
    }

    private async Task<JsonDocument> PostImageControlAsync(string path, object body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendJsonAsync(HttpMethod.Post, ImageControlUri(path), body, cancellationToken,
                bufferContent: true).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (exception.Message.IndexOf("\"image.", StringComparison.Ordinal) is var at and >= 0)
        {
            throw new ImageRuntimeException(exception.Message[(at + 1)..].TrimEnd('"', '}', ' '));
        }
    }
}
