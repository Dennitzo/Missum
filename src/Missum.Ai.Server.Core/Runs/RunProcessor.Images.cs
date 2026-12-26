using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Workers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// image.generate: the agent that orders images draws them itself. Its own language model leaves the GPU meanwhile and
/// comes back with its next turn, which goes on from the saved session; the other agent keeps working on its GPU. One
/// call can order many images; the image model is loaded once for all of them.
/// </summary>
public sealed partial class RunProcessor
{
    internal const string ImageToolName = "image.generate";
    private static readonly JsonSerializerOptions ImageJson = MissumAiProtocol.CreateJsonOptions();

    // One drawing at a time, image or video. Whoever waits for it holds no GPU lease and keeps its language model.
    private readonly SemaphoreSlim _imageGate = new(1, 1);

    /// <summary>
    /// Draws all images of one call for the run that ordered them. The chat and the project get every image at once, not
    /// only when the whole batch is ready.
    /// </summary>
    /// <param name="loaded">The source pictures the app loaded from the project.</param>
    internal async Task<AgentToolExecutionResult> DrawImagesAsync(JsonElement arguments, string runId, string operationId,
        RunRequest request, IReadOnlyList<MediaFiles.Loaded> loaded, CancellationToken cancellationToken)
    {
        try
        {
            var batch = await PrepareImagesAsync(arguments, runId, request, operationId, loaded, cancellationToken).ConfigureAwait(false);
            if (batch.Pending.Count > 0)
                await DrawOnOwnGpuAsync(ImageToolName, runId, operationId, request,
                    (plan, progress) => DrawAsync(batch, plan, progress, runId, operationId, cancellationToken), cancellationToken).ConfigureAwait(false);
            return await WithBatchHintAsync(batch.Result(), batch.Orders, ImageToolName, ImageSettings.Batch,
                "Du bestellst Bilder einzeln; dafür wechseln die Modelle jedes Mal. Bestelle alle noch fehlenden Bilder zusammen in einem Aufruf mit images und prüfe sie danach gemeinsam.",
                runId, operationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return ImageFailure(exception);
        }
    }

    /// <summary>
    /// A subagent may only unload an instance it works on. After a restart, or when its main agent has left the wait for
    /// another session, it first needs the copy or its waiting main agent back.
    /// </summary>
    private async Task WaitForOwnInstanceAsync(string runId, SubagentRunContext? relation, CancellationToken cancellationToken)
    {
        if (relation is null || _subagents.IsPlaced(runId)) return;
        if (SubagentLeaseMode(relation) == GpuLeaseMode.CodingSecondary)
        {
            _ = _subagents.Enter(runId);
            await _subagents.WaitForSlotAsync(runId, cancellationToken).ConfigureAwait(false);
        }
        else await _subagents.WaitUntilAwaitedAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the GPU of the ordering agent to the image or video model for as long as <paramref name="draw"/> runs: its own
    /// language model leaves it first. Two orders never draw at the same time.
    /// </summary>
    private async Task DrawOnOwnGpuAsync(string tool, string runId, string operationId, RunRequest request,
        Func<ImagePlan, Func<string, int, int, int, int, Task>, Task> draw, CancellationToken cancellationToken)
    {
        var video = tool == VideoToolName;
        await WaitForOwnInstanceAsync(runId, request.Subagent, cancellationToken).ConfigureAwait(false);
        if (!await _imageGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            await ReportDrawingAsync(tool, runId, operationId, "wartet auf die Bilder oder Videos eines anderen Agenten").ConfigureAwait(false);
            await _imageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            // The lane of this agent: nothing loads a language model there while the drawing has the GPU.
            await using var lease = await _scheduler.AcquireAsync(video ? "video-generation" : "image-generation", runId,
                SubagentLeaseMode(request.Subagent), cancellationToken).ConfigureAwait(false);
            var instance = request.Subagent?.RuntimeInstanceId;
            var plan = await (video ? _modelRuntime.PlanVideoAsync(request.PreferredVideoModelId, instance, cancellationToken)
                : _modelRuntime.PlanImageAsync(request.PreferredImageModelId, instance, cancellationToken)).ConfigureAwait(false);
            if (plan.Unload.Count > 0)
            {
                await ReportDrawingAsync(tool, runId, operationId, $"Sprachmodell wird für das {(video ? "Videomodell" : "Bildmodell")} entladen").ConfigureAwait(false);
                // The next turn of a subagent on the copy finds its place again; that loads the copy and restores its session.
                if (_subagents.WorksOnCopy(runId)) _subagents.Unplace(runId);
                foreach (var loaded in plan.Unload) await _modelRuntime.UnloadInstanceAsync(loaded, cancellationToken).ConfigureAwait(false);
            }
            string? shown = null;
            await ShowAsync("loading", 0, 0, 0, 0).ConfigureAwait(false);
            await draw(plan, ShowAsync).ConfigureAwait(false);

            async Task ShowAsync(string phase, int image, int total, int step, int steps)
            {
                var detail = new ImageDrawingProgress(phase, image, total, step, steps, video).Describe();
                if (detail == shown) return;
                await ReportDrawingAsync(tool, runId, operationId, shown = detail).ConfigureAwait(false);
            }
        }
        finally { _imageGate.Release(); }
    }

    private async Task DrawAsync(ImageBatch batch, ImagePlan plan, Func<string, int, int, int, int, Task> progress, string runId,
        string operationId, CancellationToken cancellationToken)
    {
        try
        {
            await _modelRuntime.GenerateImagesAsync(plan, batch.RuntimeOrders(), async image =>
            {
                if (await batch.StoreAsync(_toolExecutor, image, plan.DisplayName).ConfigureAwait(false) is { } artifact)
                    await _repository.AppendEventAsync(runId, RunEventTypes.ArtifactCreated,
                        artifact with { StepId = operationId }, cancellationToken).ConfigureAwait(false);
            }, (order, failure) =>
            {
                batch.Fail(order, failure);
                return Task.CompletedTask;
            }, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (batch.HasImages && exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The images drawn so far stay; the others name the reason.
            batch.FailRest(exception);
        }
    }

    /// <summary>
    /// Ordering one image or video after the other changes the models every time. The result says so; nothing is held back.
    /// </summary>
    private async Task<AgentToolExecutionResult> WithBatchHintAsync(AgentToolExecutionResult result, int orders, string tool, string batch,
        string hint, string runId, string operationId, CancellationToken cancellationToken)
    {
        if (!result.Succeeded || orders != 1) return result;
        var recently = DateTimeOffset.UtcNow.AddMinutes(-15);
        if (!(await _repository.GetServerToolCompletedEventsAsync(runId, cancellationToken: cancellationToken).ConfigureAwait(false)).Any(item =>
            item.CreatedAt > recently && LegacyResearchContext.Text(item.Data, "tool") == tool
            && LegacyResearchContext.Text(item.Data, "toolCallId") != operationId
            && item.Data.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True
            && item.Data.TryGetProperty("result", out var earlier) && earlier.ValueKind == JsonValueKind.Object
            // A single image comes without a list; joining videos orders none.
            && (earlier.TryGetProperty(batch, out var list) ? list.ValueKind == JsonValueKind.Array && list.GetArrayLength() == 1
                : !earlier.TryGetProperty("film", out _))))
            return result;
        var receipt = JsonObject.Create(result.Result)!;
        receipt["batchHint"] = hint;
        return result with { Result = JsonSerializer.SerializeToElement(receipt, ImageJson) };
    }

    /// <summary>
    /// Everything the drawing of one call needs. Images the step has already delivered (the gateway was restarted in the
    /// middle of a batch) are kept and not drawn again.
    /// </summary>
    private async Task<ImageBatch> PrepareImagesAsync(JsonElement arguments, string runId, RunRequest request, string operationId,
        IReadOnlyList<MediaFiles.Loaded> loaded, CancellationToken cancellationToken)
    {
        var orders = ImageSettings.Orders(arguments);
        var batch = new ImageBatch(orders, !string.IsNullOrWhiteSpace(request.CodingOptions?.WorkspacePath ?? request.WorkspacePath));
        foreach (var artifact in await _repository.GetStepArtifactsAsync(runId, operationId, cancellationToken).ConfigureAwait(false))
            batch.Keep(artifact);
        for (var index = 0; index < orders.Count; index++)
        {
            var references = new List<object>();
            (int Width, int Height)? source = null;
            foreach (var reference in await _toolExecutor.ResolveImageReferencesAsync(orders, index, request.UploadIds, loaded, cancellationToken).ConfigureAwait(false))
            {
                (int Width, int Height)? size;
                if (reference.Order is { } earlier && batch.FirstImage(earlier) is not { } kept)
                {
                    references.Add(earlier);
                    size = batch.Sizes[earlier];
                }
                else
                {
                    var picture = reference;
                    if (reference.Order is { } drawn)
                        picture = await _toolExecutor.ResolveGeneratedImageAsync(batch.FirstImage(drawn)!.ArtifactId, cancellationToken).ConfigureAwait(false);
                    (var data, size) = await _toolExecutor.ReadReferencePictureAsync(picture, runId, cancellationToken).ConfigureAwait(false);
                    references.Add(data);
                }
                if (references.Count == 1) source = size;
            }
            batch.Add(references, ImageSettings.GenerationSizeOf(orders[index], source));
        }
        return batch;
    }

    /// <summary>The images of one image.generate call: what is still to be drawn, what is done and what failed.</summary>
    private sealed class ImageBatch(IReadOnlyList<JsonElement> orders, bool inProject)
    {
        private readonly SortedDictionary<(int Order, int Number), ArtifactDescriptor> _images = [];
        private readonly Dictionary<int, (string Code, string Message)> _failures = [];
        private readonly List<IReadOnlyList<object>> _references = [];
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;

        public int Orders => orders.Count;
        public List<(int Width, int Height)> Sizes { get; } = [];
        public bool HasImages => _images.Count > 0;
        public IReadOnlyList<int> Pending => [.. Enumerable.Range(0, orders.Count).Where(index => !IsComplete(index))];
        public bool IsComplete(int order) => Enumerable.Range(0, Count(order)).All(number => _images.ContainsKey((order, number)));
        public ArtifactDescriptor? FirstImage(int order) => _images.GetValueOrDefault((order, 0));

        public void Keep(ArtifactDescriptor artifact)
        {
            if (artifact.Metadata is not { } metadata || !metadata.TryGetValue("imageOrder", out var place)
                || place.Split('.') is not [var order, var number] || !int.TryParse(order, out var index) || !int.TryParse(number, out var item)) return;
            _images[(index, item)] = artifact;
            if (metadata.TryGetValue(ProjectImageFiles.MetadataKey, out var path)) _paths.Add(path);
        }

        public void Add(IReadOnlyList<object> references, (int Width, int Height) size)
        {
            _references.Add(references);
            Sizes.Add(size);
        }

        /// <summary>The missing orders. A reference to an earlier order counts within this list.</summary>
        public IReadOnlyList<ImageOrder> RuntimeOrders()
        {
            var pending = Pending.ToList();
            return [.. pending.Select(index => new ImageOrder(orders[index].GetProperty("prompt").GetString()!, Sizes[index].Width,
                Sizes[index].Height, Number(orders[index], "seed"), Count(index),
                [.. _references[index].Select(item => item is int earlier ? pending.IndexOf(earlier) : item)]))];
        }

        public async Task<ArtifactDescriptor?> StoreAsync(AgentToolExecutor executor, DrawnImage image, string model)
        {
            _drawing ??= Pending;
            var index = _drawing[image.Order];
            if (_images.ContainsKey((index, image.Number))) return null;
            var settings = ImageSettings.FromArguments(orders[index]);
            var metadata = new Dictionary<string, string>(settings.IsEmpty ? [] : settings.Metadata(), StringComparer.Ordinal)
            {
                ["model"] = model,
                ["seed"] = image.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["imageOrder"] = FormattableString.Invariant($"{index}.{image.Number}"),
            };
            // Generated images belong to the open project: a fixed, readable path in assets/images/.
            if (inProject) metadata[ProjectImageFiles.MetadataKey] = ProjectImageFiles.Next(orders[index], image.Number, _started, _paths);
            return _images[(index, image.Number)] = await executor.ImportGeneratedImageAsync(image.Data, $"image-{image.Seed}.png", metadata,
                CancellationToken.None).ConfigureAwait(false);
        }

        private IReadOnlyList<int>? _drawing;

        public void Fail(int order, ImageRuntimeException failure)
        {
            _drawing ??= Pending;
            _failures[_drawing[order]] = DescribeImageFailure(failure);
        }

        public void FailRest(Exception failure)
        {
            foreach (var index in Pending) _failures.TryAdd(index, DescribeImageFailure(failure));
        }

        public AgentToolExecutionResult Result()
        {
            var artifacts = _images.Values.ToArray();
            if (artifacts.Length == 0)
            {
                var (code, message) = _failures.Count > 0 ? _failures.OrderBy(static item => item.Key).First().Value
                    : DescribeImageFailure(new ImageRuntimeException("image.no_result"));
                return ImageFailure(code, message);
            }
            var model = artifacts[0].Metadata!["model"];
            var files = artifacts.Select(ProjectFile).OfType<string>().ToArray();
            var note = files.Length > 0 ? ProjectImageFiles.Note : null;
            if (orders.Count == 1)
            {
                var settings = ImageSettings.FromArguments(orders[0]);
                var saved = settings.SavedSize(Sizes[0].Width, Sizes[0].Height);
                return new(JsonSerializer.SerializeToElement(new
                {
                    success = true, provider = "stable-diffusion.cpp", model,
                    size = new { width = saved.Width, height = saved.Height },
                    settings = settings.IsEmpty ? null : settings.Describe(),
                    note = settings.NeedsPostProcessing
                        ? "Missum wendet " + settings.Describe() + " beim Speichern an; die gespeicherte Datei hat diese Einstellungen."
                        : null,
                    error = _failures.TryGetValue(0, out var partly) ? partly.Message : null,
                    artifacts, projectFiles = files.Length > 0 ? files : null, projectNote = note,
                }, ImageJson), artifacts);
            }
            var ready = Enumerable.Range(0, orders.Count).Count(IsComplete);
            return new(JsonSerializer.SerializeToElement(new
            {
                success = true, provider = "stable-diffusion.cpp", model,
                summary = ready == orders.Count ? $"Alle {ready} Bilder sind fertig."
                    : $"{ready} von {orders.Count} Bildern sind fertig. Bestelle nur die fehlenden erneut (error nennt den Grund), wieder zusammen in einem Aufruf.",
                images = Enumerable.Range(0, orders.Count).Select(index =>
                {
                    var settings = ImageSettings.FromArguments(orders[index]);
                    var (width, height) = settings.SavedSize(Sizes[index].Width, Sizes[index].Height);
                    var own = _images.Where(item => item.Key.Order == index).Select(static item => item.Value).ToArray();
                    var paths = own.Select(ProjectFile).OfType<string>().ToArray();
                    return new
                    {
                        name = orders[index].TryGetProperty("name", out var name) ? name.GetString() : null,
                        success = IsComplete(index),
                        projectFile = paths.Length == 1 ? paths[0] : null,
                        projectFiles = paths.Length > 1 ? paths : null,
                        artifactId = inProject || own.Length == 0 ? null : own[0].ArtifactId,
                        width, height, settings = settings.IsEmpty ? null : settings.Describe(),
                        error = _failures.TryGetValue(index, out var failure) ? failure.Message : null,
                    };
                }).ToArray(),
                projectNote = note?.Replace("projectFiles", "projectFile", StringComparison.Ordinal),
            }, ImageJson), artifacts);
        }

        private int Count(int index) => Number(orders[index], "count") ?? 1;

        private static int? Number(JsonElement order, string name) =>
            order.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    private static string? ProjectFile(ArtifactDescriptor artifact) => artifact.Metadata?.GetValueOrDefault(ProjectImageFiles.MetadataKey);

    /// <summary>Shows on the step how far the images or videos are.</summary>
    private async Task ReportDrawingAsync(string tool, string runId, string operationId, string detail)
    {
        try
        {
            await _repository.TryAppendProgressEventAsync(runId, RunEventTypes.ServerToolProgress,
                new ServerToolProgressEvent(tool, operationId, detail)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            // Progress is only shown; the drawing never depends on it.
        }
    }

    private static AgentToolExecutionResult ImageFailure(Exception exception)
    {
        var (code, message) = DescribeImageFailure(exception);
        return ImageFailure(code, message);
    }

    private static AgentToolExecutionResult ImageFailure(string code, string message) =>
        new(JsonSerializer.SerializeToElement(new { success = false, errorCode = code, message }, ImageJson),
            [], Succeeded: false, ErrorCode: code, ErrorMessage: message);

    private static (string Code, string Message) DescribeImageFailure(Exception exception)
    {
        var code = (exception as ImageRuntimeException)?.Code ?? "image.generation_failed";
        var message = code switch
        {
            "image.model_missing" => "Es ist kein Bildmodell installiert. Lade im Modell Hub ein Text-to-Image-Modell.",
            "image.model_incomplete" => "Dem Bildmodell fehlen Dateien: " + Detail() + " Lade sie im Modell Hub nach.",
            "image.runtime_missing" => "Die Laufzeit stable-diffusion.cpp ließ sich nicht installieren: " + Detail(),
            "image.reference_missing" => "Das Vorlagenbild ist nicht verfügbar: " + Detail()
                + ". Nimm die uploadId aus der Zeile vor dem Bild im Gespräch oder den Pfad des Bildes im Projekt.",
            "image.reference_order" => "Die Vorlage " + Detail()
                + " steht in images nicht vor dem Bild, das auf ihr aufbaut. Stelle sie davor.",
            "image.reference_failed" => "Das Bild wurde nicht gezeichnet, weil seine Vorlage aus demselben Auftrag fehlgeschlagen ist.",
            "image.references_unsupported" => "Das ausgewählte Bildmodell kann vorhandene Bilder nicht verändern.",
            "image.timeout" => "Das Bild kam 60 Minuten lang nicht voran und wurde beendet. Wähle eine kleinere Auflösung.",
            _ => "Das Bild konnte nicht erzeugt werden: " + exception.Message,
        };
        return (code, message);

        string Detail() => ((ImageRuntimeException)exception).Detail;
    }
}
