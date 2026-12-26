using System.Globalization;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Workers;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// video.generate works like image.generate: the video model draws on the GPU of the agent that orders. Every video comes
/// back as a raw AVI, which the media worker turns into an MP4 beside the next drawing. Videos of one call can continue each
/// other, and join makes one film of them or of existing videos.
/// </summary>
public sealed partial class RunProcessor
{
    internal const string VideoToolName = "video.generate";
    private const string VideoOrderKey = "videoOrder", FilmOrder = "film";

    /// <param name="pictures">How many sheets with frames the model may get to see with the result; 0 when it sees no pictures.</param>
    /// <param name="loaded">The pictures and videos the app loaded from the project.</param>
    internal async Task<AgentToolExecutionResult> DrawVideosAsync(JsonElement arguments, string runId, string operationId,
        RunRequest request, int pictures, IReadOnlyList<MediaFiles.Loaded> loaded, CancellationToken cancellationToken)
    {
        try
        {
            var batch = await PrepareVideosAsync(arguments, runId, request, operationId, loaded, cancellationToken).ConfigureAwait(false);
            if (batch.Pending.Count > 0)
            {
                try
                {
                    await DrawOnOwnGpuAsync(VideoToolName, runId, operationId, request,
                        (plan, progress) => DrawAsync(batch, plan, progress, runId, operationId, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (!batch.Storing.IsCompleted)
                        await ReportDrawingAsync(VideoToolName, runId, operationId,
                            new ImageDrawingProgress("encoding", batch.Orders, batch.Orders, Video: true).Describe()).ConfigureAwait(false);
                    await batch.Storing.ConfigureAwait(false);
                }
                finally { await batch.Storing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            }
            await JoinAsync(batch, runId, operationId, cancellationToken).ConfigureAwait(false);
            return await WithBatchHintAsync(batch.Result(pictures), batch.Orders, VideoToolName, VideoSettings.Batch,
                "Du bestellst Videos einzeln; dafür wechseln die Modelle jedes Mal. Bestelle alle noch fehlenden Videos zusammen in einem Aufruf mit videos und prüfe sie danach gemeinsam.",
                runId, operationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            var (code, message) = DescribeVideoFailure(exception);
            return ImageFailure(code, message);
        }
    }

    private async Task DrawAsync(VideoBatch batch, ImagePlan plan, Func<string, int, int, int, int, Task> progress, string runId,
        string operationId, CancellationToken cancellationToken)
    {
        try
        {
            await _modelRuntime.GenerateVideosAsync(plan, batch.RuntimeOrders(), _toolExecutor.SharedVideoFolder, video =>
            {
                batch.Drawn(video.Order);
                batch.Storing = StoreAsync(batch.Storing, batch, video, plan.DisplayName, runId, operationId, cancellationToken);
                return Task.CompletedTask;
            }, (order, failure) =>
            {
                batch.Fail(batch.IndexOf(order), failure);
                return Task.CompletedTask;
            }, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (batch.HasDrawn && exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The videos drawn so far stay; the others name the reason.
            batch.FailRest(exception);
        }
    }

    /// <summary>Makes the MP4 of one drawn video after the one before it. The chat and the project get it at once.</summary>
    private async Task StoreAsync(Task before, VideoBatch batch, DrawnVideo video, string model, string runId, string operationId,
        CancellationToken cancellationToken)
    {
        var index = batch.IndexOf(video.Order);
        try
        {
            await before.ConfigureAwait(false);
            var (fileName, metadata) = batch.Describe(index);
            metadata["model"] = model;
            metadata["seed"] = video.Seed.ToString(CultureInfo.InvariantCulture);
            var settings = batch.Settings[index];
            var artifact = await MediaAsync(() => _toolExecutor.EncodeVideoAsync([new(video.Path, Video: true)], settings.Width, settings.Height,
                settings.Sound, fileName, metadata, cancellationToken), cancellationToken).ConfigureAwait(false);
            batch.Keep(artifact);
            await _repository.AppendEventAsync(runId, RunEventTypes.ArtifactCreated, artifact with { StepId = operationId }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            batch.Fail(index, exception);
        }
        finally { WorkerOrchestrator.DeleteTemporary(video.Path); }
    }

    /// <summary>A drawn video took minutes; a media worker that is just starting must not cost it.</summary>
    private static async Task<T> MediaAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await work().ConfigureAwait(false); }
            catch (HttpRequestException exception) when (attempt < 4
                && exception.StatusCode is null or >= System.Net.HttpStatusCode.InternalServerError)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                throw new ImageRuntimeException("video.media_failed: " + exception.Message
                    + (exception is WorkerRequestException { Detail: { Length: > 0 } detail } ? " " + detail : ""));
            }
        }
    }

    private async Task JoinAsync(VideoBatch batch, string runId, string operationId, CancellationToken cancellationToken)
    {
        if (batch.Parts.Count == 0 || batch.Film is not null) return;
        if (batch.MissingParts() is { Count: > 0 } missing)
        {
            batch.FailFilm(new ImageRuntimeException("video.join_incomplete: " + string.Join(", ", missing)));
            return;
        }
        await ReportDrawingAsync(VideoToolName, runId, operationId, new ImageDrawingProgress("joining", Video: true).Describe()).ConfigureAwait(false);
        try
        {
            var parts = new List<ImageReference>();
            foreach (var part in batch.Parts)
                parts.Add(part.Order is { } order
                    ? await _toolExecutor.ResolveGeneratedImageAsync(batch.Video(order)!.ArtifactId, cancellationToken).ConfigureAwait(false) : part);
            // The film gets the size of its first part.
            var size = SizeOf(parts[0].Artifact?.Descriptor);
            if (size is null)
            {
                var still = await MediaAsync(() => _toolExecutor.GetStillAsync(AgentToolExecutor.SourceOf(parts[0]), null, cancellationToken), cancellationToken).ConfigureAwait(false);
                WorkerOrchestrator.DeleteTemporary(still.Path);
                size = (still.Width / 2 * 2, still.Height / 2 * 2);
            }
            var (fileName, metadata) = batch.DescribeFilm();
            var film = await MediaAsync(() => _toolExecutor.EncodeVideoAsync([.. parts.Select(AgentToolExecutor.SourceOf)], size.Value.Width,
                size.Value.Height, batch.FilmSound, fileName, metadata, cancellationToken), cancellationToken).ConfigureAwait(false);
            batch.Keep(film);
            await _repository.AppendEventAsync(runId, RunEventTypes.ArtifactCreated, film with { StepId = operationId }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            batch.FailFilm(exception);
        }
    }

    private static (int Width, int Height)? SizeOf(ArtifactDescriptor? video) =>
        int.TryParse(video?.Metadata?.GetValueOrDefault(WorkerOrchestrator.VideoWidth), CultureInfo.InvariantCulture, out var width)
        && int.TryParse(video?.Metadata?.GetValueOrDefault(WorkerOrchestrator.VideoHeight), CultureInfo.InvariantCulture, out var height)
            ? (width, height) : null;

    /// <summary>
    /// Everything one call needs, checked before a model has to leave: the pictures the videos start and end with and the
    /// videos to join. Videos the step has already delivered (the gateway was restarted meanwhile) are not drawn again.
    /// </summary>
    private async Task<VideoBatch> PrepareVideosAsync(JsonElement arguments, string runId, RunRequest request, string operationId,
        IReadOnlyList<MediaFiles.Loaded> loaded, CancellationToken cancellationToken)
    {
        var orders = VideoSettings.Orders(arguments);
        var batch = new VideoBatch(arguments, orders, !string.IsNullOrWhiteSpace(request.CodingOptions?.WorkspacePath ?? request.WorkspacePath));
        foreach (var artifact in await _repository.GetStepArtifactsAsync(runId, operationId, cancellationToken).ConfigureAwait(false))
            batch.Keep(artifact);
        foreach (var id in VideoSettings.Parts(arguments))
            batch.Parts.Add(await _toolExecutor.ResolveReferenceAsync(orders, orders.Count, id, null, loaded, images: false, videos: true, cancellationToken).ConfigureAwait(false));
        for (var index = 0; index < orders.Count; index++)
        {
            var stills = new List<MediaStill>();
            try
            {
                (int Width, int Height)? shape = batch.Video(index) is { } done ? SizeOf(done) : null;
                var ends = new object?[2];
                foreach (var (argument, place) in new[] { (VideoSettings.StartImage, 0), (VideoSettings.EndImage, 1) })
                {
                    if (batch.Video(index) is not null || LegacyResearchContext.Text(orders[index], argument) is not { Length: > 0 } id) continue;
                    var reference = await _toolExecutor.ResolveReferenceAsync(orders, index, id, place == 0 ? request.UploadIds : null, loaded,
                        images: true, videos: true, cancellationToken).ConfigureAwait(false);
                    if (reference.Order is { } earlier)
                    {
                        if (batch.Video(earlier) is not { } kept)
                        {
                            ends[place] = earlier;
                            shape ??= (batch.Settings[earlier].Width, batch.Settings[earlier].Height);
                            continue;
                        }
                        reference = await _toolExecutor.ResolveGeneratedImageAsync(kept.ArtifactId, cancellationToken).ConfigureAwait(false);
                    }
                    var still = await MediaAsync(() => _toolExecutor.GetStillAsync(AgentToolExecutor.SourceOf(reference), null, cancellationToken), cancellationToken).ConfigureAwait(false);
                    stills.Add(still);
                    ends[place] = still;
                    shape ??= (still.Width, still.Height);
                }
                var settings = VideoSettings.FromArguments(orders[index], shape);
                for (var place = 0; place < ends.Length; place++)
                {
                    if (ends[place] is not MediaStill still) continue;
                    var fitted = await MediaAsync(() => _toolExecutor.GetStillAsync(new(still.Path, Video: false), settings.DrawnSize, cancellationToken), cancellationToken).ConfigureAwait(false);
                    stills.Add(fitted);
                    ends[place] = await File.ReadAllBytesAsync(fitted.Path, cancellationToken).ConfigureAwait(false);
                }
                batch.Add(settings, ends[0], ends[1]);
            }
            finally { stills.ForEach(static still => WorkerOrchestrator.DeleteTemporary(still.Path)); }
        }
        return batch;
    }

    /// <summary>
    /// The videos of one video.generate call: what is still to be drawn, what is done and what failed. MP4 files are made
    /// while the next video is drawn, so both sides use it at the same time.
    /// </summary>
    private sealed class VideoBatch(JsonElement arguments, IReadOnlyList<JsonElement> orders, bool inProject)
    {
        private readonly Lock _lock = new();
        private readonly SortedDictionary<int, ArtifactDescriptor> _videos = [];
        private readonly SortedDictionary<int, (string Code, string Message)> _failures = [];
        private readonly HashSet<int> _drawn = [];
        private readonly List<(object? Start, object? End)> _ends = [];
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
        private List<int> _drawing = [];
        private (string Code, string Message)? _filmFailure;

        public int Orders => orders.Count;
        public List<VideoSettings> Settings { get; } = [];
        /// <summary>The videos to join in playing order: orders of this call or files that exist already.</summary>
        public List<ImageReference> Parts { get; } = [];
        public ArtifactDescriptor? Film { get; private set; }
        public bool FilmSound => !(arguments.TryGetProperty("sound", out var sound) && sound.ValueKind == JsonValueKind.False);
        public Task Storing { get; set; } = Task.CompletedTask;
        public bool HasDrawn { get { lock (_lock) return _drawn.Count > 0; } }
        public IReadOnlyList<int> Pending { get { lock (_lock) return [.. Enumerable.Range(0, orders.Count).Where(index => !_videos.ContainsKey(index))]; } }
        public ArtifactDescriptor? Video(int order) { lock (_lock) return _videos.GetValueOrDefault(order); }
        public int IndexOf(int runtimeOrder) => _drawing[runtimeOrder];
        public void Drawn(int runtimeOrder) { lock (_lock) _drawn.Add(_drawing[runtimeOrder]); }

        public void Keep(ArtifactDescriptor artifact)
        {
            if (artifact.Metadata?.GetValueOrDefault(VideoOrderKey) is not { } place) return;
            lock (_lock)
            {
                if (place == FilmOrder) Film = artifact;
                else if (int.TryParse(place, CultureInfo.InvariantCulture, out var index)) _videos[index] = artifact;
                if (ProjectFile(artifact) is { } path) _paths.Add(path);
            }
        }

        public void Add(VideoSettings settings, object? start, object? end)
        {
            Settings.Add(settings);
            _ends.Add((start, end));
        }

        /// <summary>The missing orders. A reference to an earlier order counts within this list.</summary>
        public IReadOnlyList<VideoOrder> RuntimeOrders()
        {
            var pending = Pending.ToList();
            _drawing = pending;
            return [.. pending.Select(index =>
            {
                var (settings, (width, height)) = (Settings[index], Settings[index].DrawnSize);
                return new VideoOrder(orders[index].GetProperty("prompt").GetString()!, width, height, settings.Frames, VideoSettings.FramesPerSecond,
                    orders[index].TryGetProperty("seed", out var seed) && seed.ValueKind == JsonValueKind.Number && seed.TryGetInt32(out var number) ? number : null,
                    Within(_ends[index].Start), Within(_ends[index].End));
            })];

            object? Within(object? end) => end is int earlier ? pending.IndexOf(earlier) : end;
        }

        /// <summary>The file name of one video and what its artifact tells about it.</summary>
        public (string FileName, Dictionary<string, string> Metadata) Describe(int index) =>
            Describe(Name(index), orders[index].GetProperty("prompt").GetString() ?? "", index.ToString(CultureInfo.InvariantCulture));

        public (string FileName, Dictionary<string, string> Metadata) DescribeFilm() => Describe(FilmName, "", FilmOrder);

        private (string, Dictionary<string, string>) Describe(string? name, string prompt, string place)
        {
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { [VideoOrderKey] = place };
            // Generated videos belong to the open project: a fixed, readable path in assets/videos/.
            lock (_lock) if (inProject) metadata[ProjectImageFiles.MetadataKey] = ProjectVideoFiles.Next(name, prompt, _started, _paths);
            return (ProjectVideoFiles.Slug(name, prompt) + ".mp4", metadata);
        }

        private string? Name(int index) => LegacyResearchContext.Text(orders[index], "name");

        /// <summary>The name beside a list belongs to the film; that of a single order is the name of its video.</summary>
        private string FilmName => LegacyResearchContext.Text(arguments, "name") is not { Length: > 0 } name ? "film"
            : arguments.TryGetProperty("prompt", out _) && !arguments.TryGetProperty(VideoSettings.Batch, out _) ? name + "-film" : name;

        public void Fail(int index, Exception failure) { lock (_lock) _failures[index] = DescribeVideoFailure(failure); }

        public void FailRest(Exception failure)
        {
            lock (_lock) foreach (var index in _drawing.Where(index => !_drawn.Contains(index))) _failures.TryAdd(index, DescribeVideoFailure(failure));
        }

        public void FailFilm(Exception failure) => _filmFailure = DescribeVideoFailure(failure);

        public IReadOnlyList<string> MissingParts() => [.. Parts.Where(part => part.Order is { } order && Video(order) is null).Select(static part => part.Key).Distinct()];

        public AgentToolExecutionResult Result(int pictures)
        {
            var artifacts = _videos.Values.Concat(Film is null ? [] : [Film]).ToArray();
            if (artifacts.Length == 0)
            {
                var (code, message) = _failures.Count > 0 ? _failures.First().Value : _filmFailure
                    ?? DescribeVideoFailure(new ImageRuntimeException("video.no_result"));
                return ImageFailure(code, message);
            }
            // A film only of existing videos is new to the model as a whole; the parts of a new one are shown themselves.
            var sheets = (_videos.Count > 0 ? _videos.Values : (IEnumerable<ArtifactDescriptor>)[Film!]).Select(Sheet).OfType<ConversationPicture>()
                .Take(pictures).ToArray();
            var result = JsonSerializer.SerializeToElement(new
            {
                success = true, provider = "stable-diffusion.cpp", model = _videos.Values.FirstOrDefault()?.Metadata!["model"],
                summary = orders.Count < 2 ? null : _videos.Count == orders.Count ? $"Alle {orders.Count} Videos sind fertig."
                    : $"{_videos.Count} von {orders.Count} Videos sind fertig. Bestelle nur die fehlenden erneut (error nennt den Grund), wieder zusammen in einem Aufruf.",
                videos = orders.Count == 0 ? null : Enumerable.Range(0, orders.Count).Select(index =>
                    Describe(Name(index), _videos.GetValueOrDefault(index), Settings[index].Note,
                        _failures.TryGetValue(index, out var failure) ? failure.Message : null)).ToArray(),
                film = Parts.Count == 0 ? null : Describe(FilmName, Film, null, _filmFailure?.Message),
                projectNote = inProject ? ProjectVideoFiles.Note : null,
                preview = sheets.Length == 0 ? null : "Auf dieses Ergebnis folgt zu jedem Video ein Blatt mit Einzelbildern vom ersten bis zum letzten, zeilenweise, mit Nummer und Zeit. "
                    + "Jedes Feld ist das ganze Bild zu seiner Zeit: Wohin sich etwas bewegt, sagt seine Lage innerhalb der Felder, nicht die Stelle des Feldes im Blatt. "
                    + "Prüfe daran Motiv, Ablauf und Übergänge. Bewegung zwischen den Einzelbildern und Ton zeigt es nicht.",
            }, ImageJson);
            return new(result, artifacts) { Pictures = sheets.Length == 0 ? null : sheets };
        }

        private object Describe(string? name, ArtifactDescriptor? video, string? note, string? error)
        {
            var size = SizeOf(video);
            return new
            {
                name, success = video is not null,
                projectFile = video is null ? null : ProjectFile(video),
                artifactId = inProject ? null : video?.ArtifactId,
                seconds = double.TryParse(video?.Metadata!.GetValueOrDefault(WorkerOrchestrator.VideoSeconds), CultureInfo.InvariantCulture, out var seconds)
                    ? seconds : (double?)null,
                width = size?.Width, height = size?.Height,
                sound = video is null ? (bool?)null : video.Metadata!.GetValueOrDefault(WorkerOrchestrator.VideoSound) == "true",
                note, error,
            };
        }

        private static ConversationPicture? Sheet(ArtifactDescriptor video) =>
            video.Metadata?.GetValueOrDefault(WorkerOrchestrator.VideoSheet) is not { } sheet ? null
                : new(sheet, ProjectFile(video) ?? video.ArtifactId, video.FileName, video.Metadata.GetValueOrDefault(WorkerOrchestrator.VideoSheetHash) ?? sheet,
                    "Einzelbilder des Videos, zeilenweise, bei " + video.Metadata.GetValueOrDefault(WorkerOrchestrator.VideoSheetSeconds) + " s");
    }

    private static (string Code, string Message) DescribeVideoFailure(Exception exception)
    {
        var failure = exception as ImageRuntimeException;
        var kind = failure?.Kind ?? "generation_failed";
        var message = kind switch
        {
            "model_missing" => "Es ist kein Videomodell installiert. Lade im Modell Hub ein Text-to-Video-Modell (LTX-2.5).",
            "model_incomplete" => "Dem Videomodell fehlen Dateien: " + failure!.Detail + " Lade sie im Modell Hub nach.",
            "runtime_missing" => "Die Laufzeit stable-diffusion.cpp ließ sich nicht installieren: " + failure!.Detail,
            "reference_missing" => "Das Bild oder Video ist nicht verfügbar: " + failure!.Detail + ". Nimm die uploadId eines Anhangs, den Pfad des Bildes "
                + "oder Videos im Projekt oder den name eines früheren Eintrags.",
            "reference_order" => failure!.Detail + " steht in videos nicht vor dem Video, das daran anschließt. Stelle es davor.",
            "reference_failed" => "Das Video wurde nicht erstellt, weil das Video, an das es anschließt, fehlgeschlagen ist.",
            "join_incomplete" => "Der Film wurde nicht zusammengefügt, weil Teile fehlen: " + failure!.Detail
                + ". Bestelle sie neu und füge danach alle Teile mit join und ihren Pfaden zusammen.",
            "timeout" => "Das Video kam 60 Minuten lang nicht voran und wurde beendet. Wähle eine kleinere Auflösung oder eine kürzere Dauer.",
            "media_failed" => "Der Mediendienst konnte das Bild oder Video nicht verarbeiten: " + failure!.Detail,
            _ => "Das Video konnte nicht erzeugt werden: " + exception.Message,
        };
        return ("video." + kind, message);
    }
}
