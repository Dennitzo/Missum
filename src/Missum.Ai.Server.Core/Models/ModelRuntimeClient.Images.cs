using System.Net.Http;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Models;

/// <summary>
/// Where the next images or videos are drawn. <paramref name="Unload"/> names the language model instances of the ordering
/// agent, which make room first; the other agent keeps its instance.
/// </summary>
public sealed record ImagePlan(string ModelId, string DisplayName, int GpuIndex, IReadOnlyList<string> Unload);

/// <summary>One image to draw. A reference is a picture (byte[]) or the index (int) of an earlier order of the same call.</summary>
public sealed record ImageOrder(string Prompt, int Width, int Height, int? Seed, int Count, IReadOnlyList<object> References);

/// <summary>Image <paramref name="Number"/> (from 0) of the order at <paramref name="Order"/>.</summary>
public sealed record DrawnImage(int Order, int Number, int Seed, byte[] Data);

/// <summary>
/// One video to make. An end is a picture (byte[]) of exactly this size, or the index (int) of an earlier order of the same
/// call, whose last frame is meant.
/// </summary>
public sealed record VideoOrder(string Prompt, int Width, int Height, int Frames, int FramesPerSecond, int? Seed, object? StartImage, object? EndImage);

/// <summary>The video of the order at <paramref name="Order"/> as the runtime made it: an AVI at <paramref name="Path"/> that belongs to the receiver.</summary>
public sealed record DrawnVideo(int Order, int Seed, string Path);

/// <summary>The native supervisor refused or failed an image or video order; <see cref="Code"/> starts its message.</summary>
public sealed class ImageRuntimeException(string detail) : InvalidOperationException(detail)
{
    public string Code { get; } = detail.StartsWith("image.", StringComparison.Ordinal) || detail.StartsWith("video.", StringComparison.Ordinal)
        ? detail.Split([':', ' '], 2)[0] : "image.generation_failed";

    /// <summary>What went wrong, without saying whether for an image or a video.</summary>
    public string Kind => Code[(Code.IndexOf('.', StringComparison.Ordinal) + 1)..];

    /// <summary>The text after the code.</summary>
    public string Detail => Message.Length > Code.Length && Message.StartsWith(Code, StringComparison.Ordinal) ? Message[(Code.Length + 1)..].Trim() : "";
}

public sealed partial class ModelRuntimeClient
{
    private string ImageControlUri(string path) => new UriBuilder(_options.ModelRuntimeUri)
        { Port = _options.ModelRuntimeUri.Port + 1, Path = path, Query = "" }.Uri.AbsoluteUri;

    /// <summary>The installed image and video models, also those that lack files.</summary>
    public async Task<(IReadOnlyList<ImageModelStatus> Images, IReadOnlyList<ImageModelStatus> Videos)> GetImageModelsAsync(
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var json = await PostImageControlAsync("/images/models", new { }, timeout.Token).ConfigureAwait(false);
            return (Read(json.RootElement, "models"), Read(json.RootElement, "videos"));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or KeyNotFoundException
            or ImageRuntimeException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return ([], []);
        }

        static ImageModelStatus[] Read(JsonElement answer, string kind) => !answer.TryGetProperty(kind, out var models) ? []
            : [.. models.EnumerateArray().Select(static item => new ImageModelStatus(
                item.GetProperty("id").GetString()!, item.GetProperty("displayName").GetString()!,
                item.GetProperty("missing").EnumerateArray().Select(static name => name.GetString()!).ToArray()))];
    }

    /// <param name="modelId">The image model the user selected, or null for the default.</param>
    /// <param name="instanceId">The language model instance of the subagent that orders images; null for the main agent.</param>
    public Task<ImagePlan> PlanImageAsync(string? modelId, string? instanceId = null, CancellationToken cancellationToken = default) =>
        PlanDrawingAsync("/images/plan", modelId, instanceId, cancellationToken);

    /// <summary>As <see cref="PlanImageAsync"/>, for the video model.</summary>
    public Task<ImagePlan> PlanVideoAsync(string? modelId, string? instanceId = null, CancellationToken cancellationToken = default) =>
        PlanDrawingAsync("/videos/plan", modelId, instanceId, cancellationToken);

    private async Task<ImagePlan> PlanDrawingAsync(string path, string? modelId, string? instanceId, CancellationToken cancellationToken)
    {
        var order = new { model = modelId, instance = instanceId };
        JsonDocument answer;
        try { answer = await PostImageControlAsync(path, order, cancellationToken).ConfigureAwait(false); }
        catch (HttpRequestException exception) when (exception.StatusCode is null)
        {
            // A dropped connection says nothing about the order, and planning changes nothing: ask once more.
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            answer = await PostImageControlAsync(path, order, cancellationToken).ConfigureAwait(false);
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
        await ReadDrawingAsync("/images/generate", new
        {
            model = plan.ModelId, gpuIndex = plan.GpuIndex,
            images = orders.Select(static order => new
            {
                prompt = order.Prompt, width = order.Width, height = order.Height, seed = order.Seed, count = order.Count, references = order.References,
            }),
        }, async line =>
        {
            if (line.TryGetProperty("image", out var image))
                await drawn(new(Number(image, "order"), Number(image, "number"), Number(image, "seed"),
                    image.GetProperty("data").GetBytesFromBase64())).ConfigureAwait(false);
        }, failed, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// As <see cref="GenerateImagesAsync"/>, for videos. Each one arrives in pieces and is written into <paramref name="folder"/>.
    /// </summary>
    public async Task GenerateVideosAsync(ImagePlan plan, IReadOnlyList<VideoOrder> orders, string folder, Func<DrawnVideo, Task> drawn,
        Func<int, ImageRuntimeException, Task> failed, Func<string, int, int, int, int, Task>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(drawn);
        ArgumentNullException.ThrowIfNull(failed);
        Directory.CreateDirectory(folder);
        (DrawnVideo Video, FileStream File, long Missing)? open = null;
        try
        {
            await ReadDrawingAsync("/videos/generate", new
            {
                model = plan.ModelId, gpuIndex = plan.GpuIndex,
                videos = orders.Select(static order => new
                {
                    prompt = order.Prompt, width = order.Width, height = order.Height, frames = order.Frames, fps = order.FramesPerSecond,
                    seed = order.Seed, startImage = order.StartImage, endImage = order.EndImage,
                }),
            }, async line =>
            {
                if (line.TryGetProperty("video", out var video))
                {
                    var path = Path.Combine(folder, $"video-{Guid.NewGuid():N}.avi");
                    open = (new(Number(video, "order"), Number(video, "seed"), path), File.Create(path), video.GetProperty("length").GetInt64());
                }
                else if (open is { } current && line.TryGetProperty("data", out var data))
                {
                    var bytes = data.GetBytesFromBase64();
                    await current.File.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    open = current with { Missing = current.Missing - bytes.Length };
                    if (current.Missing > bytes.Length) return;
                    await current.File.DisposeAsync().ConfigureAwait(false);
                    open = null;
                    await drawn(current.Video).ConfigureAwait(false);
                }
            }, failed, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (open is { } broken)
            {
                await broken.File.DisposeAsync().ConfigureAwait(false);
                File.Delete(broken.Video.Path);
            }
        }
    }

    /// <summary>Sends an order and reads its answer line by line: progress, results, orders that failed, and the end.</summary>
    private async Task ReadDrawingAsync(string path, object order, Func<JsonElement, Task> result, Func<int, ImageRuntimeException, Task> failed,
        Func<string, int, int, int, int, Task>? progress, CancellationToken cancellationToken)
    {
        using var response = await SendJsonAsync(HttpMethod.Post, ImageControlUri(path), order, cancellationToken, bufferContent: true)
            .ConfigureAwait(false);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new ImageRuntimeException(error.GetString() ?? "");
            if (root.TryGetProperty("finished", out _)) return;
            if (root.TryGetProperty("failed", out var failure))
                await failed(Number(failure, "order"), new(failure.GetProperty("message").GetString() ?? "")).ConfigureAwait(false);
            else if (root.TryGetProperty("progress", out var state))
            {
                if (progress is not null)
                    await progress(state.GetProperty("phase").GetString()!, Number(state, "image"), Number(state, "count"),
                        Number(state, "step"), Number(state, "steps")).ConfigureAwait(false);
            }
            else await result(root).ConfigureAwait(false);
        }
        throw new HttpRequestException("Die Laufzeit hat die Verbindung ohne Ergebnis geschlossen.");
    }

    private static int Number(JsonElement value, string name) => value.TryGetProperty(name, out var number) ? number.GetInt32() : 0;

    private async Task<JsonDocument> PostImageControlAsync(string path, object body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendJsonAsync(HttpMethod.Post, ImageControlUri(path), body, cancellationToken,
                bufferContent: true).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (Math.Max(exception.Message.IndexOf("\"image.", StringComparison.Ordinal),
            exception.Message.IndexOf("\"video.", StringComparison.Ordinal)) is var at and >= 0)
        {
            throw new ImageRuntimeException(exception.Message[(at + 1)..].TrimEnd('"', '}', ' '));
        }
    }
}
