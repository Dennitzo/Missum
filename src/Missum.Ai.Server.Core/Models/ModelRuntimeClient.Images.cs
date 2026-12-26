using System.Net.Http;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Models;

/// <summary>
/// Where the next images are drawn. <paramref name="Unload"/> names the language model instances of the ordering agent,
/// which make room first; the other agent keeps its instance.
/// </summary>
public sealed record ImagePlan(string ModelId, string DisplayName, int GpuIndex, IReadOnlyList<string> Unload);

/// <summary>One image to draw. A reference is a picture (byte[]) or the index (int) of an earlier order of the same call.</summary>
public sealed record ImageOrder(string Prompt, int Width, int Height, int? Seed, int Count, IReadOnlyList<object> References);

/// <summary>Image <paramref name="Number"/> (from 0) of the order at <paramref name="Order"/>.</summary>
public sealed record DrawnImage(int Order, int Number, int Seed, byte[] Data);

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

    /// <param name="modelId">The image model the user selected, or null for the default.</param>
    /// <param name="instanceId">The language model instance of the subagent that orders images; null for the main agent.</param>
    public async Task<ImagePlan> PlanImageAsync(string? modelId, string? instanceId = null, CancellationToken cancellationToken = default)
    {
        var order = new { model = modelId, instance = instanceId };
        JsonDocument answer;
        try { answer = await PostImageControlAsync("/images/plan", order, cancellationToken).ConfigureAwait(false); }
        catch (HttpRequestException exception) when (exception.StatusCode is null)
        {
            // A dropped connection says nothing about the order, and planning changes nothing: ask once more.
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            answer = await PostImageControlAsync("/images/plan", order, cancellationToken).ConfigureAwait(false);
        }
        using var json = answer;
        var root = json.RootElement;
        return new(root.GetProperty("modelId").GetString()!, root.GetProperty("displayName").GetString()!,
            root.GetProperty("gpuIndex").GetInt32(), [.. root.GetProperty("unload").EnumerateArray().Select(static id => id.GetString()!)]);
    }

    /// <summary>
    /// Draws all orders on the planned GPU with one load of the model. Each image is handed over as soon as it is ready;
    /// an order that fails is reported and the others go on. Cancelling closes the request, which ends the drawing at once.
    /// </summary>
    public async Task GenerateImagesAsync(ImagePlan plan, IReadOnlyList<ImageOrder> orders, Func<DrawnImage, Task> drawn,
        Func<int, ImageRuntimeException, Task> failed, Func<string, int, int, int, int, Task>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(drawn);
        ArgumentNullException.ThrowIfNull(failed);
        using var response = await SendJsonAsync(HttpMethod.Post, ImageControlUri("/images/generate"), new
        {
            model = plan.ModelId, gpuIndex = plan.GpuIndex,
            images = orders.Select(static order => new
            {
                prompt = order.Prompt, width = order.Width, height = order.Height, seed = order.Seed, count = order.Count, references = order.References,
            }),
        }, cancellationToken, bufferContent: true).ConfigureAwait(false);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new ImageRuntimeException(error.GetString() ?? "");
            if (root.TryGetProperty("finished", out _)) return;
            if (root.TryGetProperty("image", out var image))
                await drawn(new(Number(image, "order"), Number(image, "number"), Number(image, "seed"),
                    image.GetProperty("data").GetBytesFromBase64())).ConfigureAwait(false);
            else if (root.TryGetProperty("failed", out var failure))
                await failed(Number(failure, "order"), new(failure.GetProperty("message").GetString() ?? "")).ConfigureAwait(false);
            else if (progress is not null && root.TryGetProperty("progress", out var state))
                await progress(state.GetProperty("phase").GetString()!, Number(state, "image"), Number(state, "count"),
                    Number(state, "step"), Number(state, "steps")).ConfigureAwait(false);
        }
        throw new HttpRequestException("Die Bildlaufzeit hat die Verbindung ohne Ergebnis geschlossen.");

        static int Number(JsonElement value, string name) => value.TryGetProperty(name, out var number) ? number.GetInt32() : 0;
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
