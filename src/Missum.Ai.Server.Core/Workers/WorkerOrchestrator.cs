using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runtime;
using Missum.Ai.Server.Core.Storage;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Workers;

public sealed partial class WorkerOrchestrator : IDisposable
{
    internal const string ResidentSpeechWorkerName = "speech";

    private readonly WorkerApiClient _workers;
    private readonly ModelRuntimeClient _modelRuntime;
    private readonly GpuLeaseScheduler _scheduler;
    private readonly ArtifactService _artifacts;
    private readonly MissumAiServerOptions _options;
    private readonly ServerRuntimeState _runtime;
    private readonly ServiceActivityTracker? _serviceActivities;
    private readonly SemaphoreSlim _resourceTransitionGate = new(1, 1);
    // As many files as the media worker takes at once; the others wait here, where a stopped run can leave the queue.
    private readonly SemaphoreSlim _mediaGate = new(4, 4);
    private readonly SemaphoreSlim _mediaSpeechGate = new(1, 1);
    private readonly LinkedList<(string Sha256, TranscriptionResponse Speech)> _mediaSpeech = new();
    private readonly ConcurrentDictionary<string, SpeechSessionState> _speechSessions = new(StringComparer.Ordinal);

    public WorkerOrchestrator(
        WorkerApiClient workers,
        ModelRuntimeClient modelRuntime,
        GpuLeaseScheduler scheduler,
        ArtifactService artifacts,
        IOptions<MissumAiServerOptions> options,
        ServerRuntimeState runtime,
        ServiceActivityTracker? serviceActivities = null)
    {
        _workers = workers;
        _modelRuntime = modelRuntime;
        _scheduler = scheduler;
        _artifacts = artifacts;
        _options = options.Value;
        _runtime = runtime;
        _serviceActivities = serviceActivities;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(
        TranscriptionRequest request,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _scheduler.AcquireAsync(
            "speech-to-text",
            runId,
            GpuLeaseMode.Speech,
            cancellationToken).ConfigureAwait(false);
        await PrepareWorkerAsync("speech", cancellationToken).ConfigureAwait(false);
        var owner = "transcription-" + Guid.NewGuid().ToString("N");
        await AcquireRecognitionAsync(owner, LiveCaptionProfile.Dictation, cancellationToken).ConfigureAwait(false);
        try { return await _workers.TranscribeAsync(request, cancellationToken).ConfigureAwait(false); }
        finally { await ReleaseRecognitionAsync(owner).ConfigureAwait(false); }
    }

    /// <summary>
    /// The speech of a recording or a video for media.analyze. One file at a time: the second place of the speech worker
    /// stays free for dictation. What was written down once is remembered, so a closer look at a section needs no second
    /// transcription.
    /// </summary>
    public async Task<TranscriptionResponse> TranscribeMediaAsync(UploadCompleted upload, string runId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        await _mediaSpeechGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var known = _mediaSpeech.FirstOrDefault(item => item.Sha256 == upload.Sha256);
            if (known.Speech is not null) _mediaSpeech.Remove(known);
            else known = (upload.Sha256, await TranscribeAsync(new TranscriptionRequest(upload.UploadId), runId, cancellationToken).ConfigureAwait(false));
            _mediaSpeech.AddFirst(known);
            if (_mediaSpeech.Count > 32) _mediaSpeech.RemoveLast();
            return known.Speech;
        }
        finally { _mediaSpeechGate.Release(); }
    }

    public async Task<TranscriptionResponse> TranscribeLiveCaptionAsync(
        ReadOnlyMemory<byte> waveAudio,
        string? language,
        LiveCaptionMode mode,
        LiveCaptionProfile profile,
        bool isFinal,
        string sessionId,
        string? previousContext,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _scheduler.AcquireAsync(
            "live-caption",
            sessionId,
            GpuLeaseMode.Speech,
            cancellationToken).ConfigureAwait(false);
        await PrepareWorkerAsync("speech", cancellationToken).ConfigureAwait(false);
        var owner = "caption-chunk-" + Guid.NewGuid().ToString("N");
        await AcquireRecognitionAsync(owner, profile, cancellationToken).ConfigureAwait(false);
        try
        {
            return await _workers.TranscribeLiveCaptionAsync(
                waveAudio, language, mode, profile, isFinal, sessionId, previousContext, cancellationToken).ConfigureAwait(false);
        }
        finally { await ReleaseRecognitionAsync(owner).ConfigureAwait(false); }
    }

    public async Task PrepareLiveCaptionResourcesAsync(
        string sessionId,
        LiveCaptionProfile profile = LiveCaptionProfile.Captions,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _scheduler.AcquireAsync(
            "live-caption-warmup",
            sessionId,
            GpuLeaseMode.Speech,
            cancellationToken).ConfigureAwait(false);
        await PrepareWorkerAsync("speech", cancellationToken).ConfigureAwait(false);
        await AcquireRecognitionAsync(sessionId, profile, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<TranscriptionSegment> Segments, string ModelId)> TranslateCaptionSegmentsAsync(
        IReadOnlyList<TranscriptionSegment> segments,
        string sessionId,
        string? preferredGeneralModelId = null,
        CancellationToken cancellationToken = default)
    {
        var modelId = string.IsNullOrWhiteSpace(preferredGeneralModelId)
            ? _options.GeneralModelId : preferredGeneralModelId.Trim();
        if (segments.Count == 0)
        {
            return (segments, modelId);
        }
        await using var lease = await _scheduler.AcquireAsync(
            "caption-translation",
            sessionId,
            GpuLeaseMode.Exclusive,
            cancellationToken).ConfigureAwait(false);
        // CompleteChatAsync loads the selected model using its fitted runtime context.
        // A fixed server-default context can exceed the selected model's capacity.
        var status = await _modelRuntime.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var selectedModel = ModelRuntimeClient.ResolveModelStatus(status.Models, modelId, "general");
        if (selectedModel is null)
        {
            throw new InvalidOperationException(
                $"Das General-Modell '{modelId}' für die Live-Untertitel ist nicht verfügbar. Prüfe die General-AI-Auswahl und den Modellserver in den Einstellungen.");
        }
        if (selectedModel.ReasoningEfforts?.Contains("none") != true)
        {
            throw new InvalidOperationException(
                $"Das General-Modell '{modelId}' unterstützt für Live-Untertitel keinen reasoning-freien Modus.");
        }
        var input = JsonSerializer.Serialize(segments.Select(static segment => segment.Text));
        var result = await _modelRuntime.CompleteChatAsync(
            modelId,
            [
                new LmChatMessage(
                    "system",
                    "Gib jeden Textabschnitt ausschließlich auf Deutsch aus. Übersetze alle nichtdeutschen Sprachen vollständig ins natürliche Deutsche. Bewahre Bedeutung, Namen, Zahlen und Einheiten; übersetze Fachbegriffe passend zum jeweiligen Inhalt. Gemischtsprachige Abschnitte müssen ebenfalls vollständig deutsch werden. Ergänze keine Inhalte. Antworte ausschließlich als JSON-Array aus Zeichenketten, in derselben Reihenfolge und mit exakt derselben Anzahl Elemente wie die Eingabe."),
                new LmChatMessage("user", input),
            ],
            [],
            maximumOutputTokens: Math.Clamp(128 + input.Length * 2, 512, 4096),
            reasoningEffort: "none",
            responseSchema: JsonSerializer.SerializeToElement(new
            {
                type = "array",
                items = new { type = "string" },
                minItems = segments.Count,
                maxItems = segments.Count,
            }),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var content = result.Content
            ?? throw new JsonException("Caption translation did not return content.");
        var firstBracket = content.IndexOf('[', StringComparison.Ordinal);
        var lastBracket = content.LastIndexOf(']');
        if (firstBracket < 0 || lastBracket <= firstBracket)
        {
            throw new JsonException("Caption translation did not return a JSON array.");
        }
        using var document = JsonDocument.Parse(content[firstBracket..(lastBracket + 1)]);
        if (document.RootElement.ValueKind != JsonValueKind.Array
            || document.RootElement.GetArrayLength() != segments.Count)
        {
            throw new JsonException("Caption translation returned an unexpected number of segments.");
        }
        var translated = document.RootElement.EnumerateArray().Select(static item => item.GetString()).ToArray();
        if (translated.Any(static item => string.IsNullOrWhiteSpace(item)))
        {
            throw new JsonException("Caption translation returned an empty segment.");
        }
        for (var index = 0; index < translated.Length; index++)
        {
            ValidateCaptionTranslation(segments[index].Text, translated[index]!);
        }
        return (
            segments.Select((segment, index) => segment with { Text = translated[index]!.Trim() }).ToArray(),
            modelId);
    }

    internal static void ValidateCaptionTranslation(string source, string translated)
    {
        var sourceWords = source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var translatedWords = translated.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (translated.Length > Math.Max(256, source.Length * 3 + 64)
            || translatedWords > Math.Max(24, sourceWords * 4 + 8))
        {
            throw new JsonException("Caption translation expanded beyond a faithful translation.");
        }

        var sourceLower = source.ToLowerInvariant();
        var translatedLower = translated.ToLowerInvariant();
        string[] metaPhrases = ["die eingabe", "ich analysiere", "ausgabe entsprechend", "vorgabe", "json-array", "struktur und bedeutung"];
        if (metaPhrases.Any(phrase => translatedLower.Contains(phrase, StringComparison.Ordinal)
            && !sourceLower.Contains(phrase, StringComparison.Ordinal)))
        {
            throw new JsonException("Caption translation contained model commentary.");
        }
    }

    public async Task WarmSpeechResourcesAsync(CancellationToken cancellationToken = default)
    {
        await using var lease = await _scheduler.AcquireAsync("speech-startup-warmup", "server-startup", GpuLeaseMode.Speech, cancellationToken).ConfigureAwait(false);
        await PrepareWorkerAsync("speech", cancellationToken).ConfigureAwait(false);
        await ReleaseIdleRecognitionAsync().ConfigureAwait(false);
        _ = await _workers.LoadSpeechComponentAsync("tts", cancellationToken).ConfigureAwait(false);
        _runtime.WriteLog(
            "Information",
            "speech.warm",
            "Supertonic wurde vorgewärmt. Spracherkennung wird erst bei aktiver Sprachsteuerung, Untertiteln oder einer Transkription geladen.");
    }

    public async Task WarmAuxiliaryWorkersAsync(CancellationToken cancellationToken = default)
    {
        await using var lease = await _scheduler.AcquireAsync(
            "worker-startup-warmup",
            "server-startup",
            GpuLeaseMode.Shared,
            cancellationToken).ConfigureAwait(false);
        await PrepareWorkerAsync("media", cancellationToken).ConfigureAwait(false);
        _ = await _workers.LoadWorkerAsync("media", cancellationToken).ConfigureAwait(false);
        _runtime.WriteLog(
            "Information",
            "workers.shared.warm",
            "Media-Dienst wurde vorgewärmt.");
    }

    public async Task WarmAllStartupResourcesAsync(CancellationToken cancellationToken = default)
    {
        await WarmSpeechResourcesAsync(cancellationToken).ConfigureAwait(false);
        // Only TTS is resident for the
        // Docker-stack lifetime. Startup never selects an native llama model: an
        // already loaded model is preserved and the next AI run chooses its target.
        _runtime.WriteLog(
            "Information",
            "models.startup.on_demand",
            "native llama-Modelle werden ausschließlich durch konkrete AI-Läufe geladen; der vorhandene Modellzustand bleibt unverändert.");
    }

    public async Task<SpeechSessionSnapshot> BeginSpeechSessionAsync(
        SpeechSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        await PrepareWorkerAsync("speech", cancellationToken).ConfigureAwait(false);
        var sessionId = $"speech-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var worker = await _workers.BeginSpeechSessionAsync(
            sessionId,
            request.Profile,
            cancellationToken).ConfigureAwait(false);
        var state = new SpeechSessionState(
            sessionId,
            request.Profile,
            worker.Provider,
            now);
        if (!_speechSessions.TryAdd(sessionId, state))
        {
            throw new InvalidOperationException("Die Vorlesesitzung konnte nicht registriert werden.");
        }
        return state.Snapshot();
    }

    public Task<SpeechParagraphResponse> SynthesizeSpeechParagraphAsync(
        string sessionId,
        SpeechParagraphRequest request,
        CancellationToken cancellationToken = default) =>
        SynthesizeSpeechParagraphCoreAsync(sessionId, request, transientPlayback: true, cancellationToken);

    private async Task<SpeechParagraphResponse> SynthesizeSpeechParagraphCoreAsync(
        string sessionId, SpeechParagraphRequest request, bool transientPlayback, CancellationToken cancellationToken)
    {
        if (!_speechSessions.TryGetValue(sessionId, out var state))
        {
            throw new KeyNotFoundException("Die Vorlesesitzung wurde nicht gefunden.");
        }

        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var synthesis = await SynthesizeDeterministicallyAsync(
                state,
                request,
                cancellationToken).ConfigureAwait(false);
            var result = synthesis.Result;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            var metadata = SpeechArtifactMetadata(result.Metadata, transientPlayback);
            var artifact = await ImportAsync(
                result.RelativePath,
                result.FileName,
                result.MediaType,
                metadata,
                cancellationToken).ConfigureAwait(false);
            return new SpeechParagraphResponse(
                artifact,
                state.Provider,
                request.ParagraphIndex,
                ReadMetadataDouble(result.Metadata, "durationSeconds"),
                ReadMetadataInt(result.Metadata, "sampleRate"),
                synthesis.Timings,
                synthesis.AlignmentStatus,
                synthesis.AlignmentConfidence);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    internal static IReadOnlyDictionary<string, string>? SpeechArtifactMetadata(
        IReadOnlyDictionary<string, string>? metadata, bool transientPlayback) => transientPlayback
        ? new Dictionary<string, string>(metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal)
            { ["purpose"] = "speech-playback", ["transient"] = "true" }
        : metadata;

    public async Task<SpeechSessionSnapshot> EndSpeechSessionAsync(
        string sessionId,
        bool cancelled,
        CancellationToken cancellationToken = default)
    {
        if (!_speechSessions.TryRemove(sessionId, out var state))
        {
            throw new KeyNotFoundException("Die Vorlesesitzung wurde nicht gefunden.");
        }

        // Signal the worker before waiting for an in-flight paragraph so the
        // Supertonic chunk loop can stop promptly.
        _ = await _workers.EndSpeechSessionAsync(
            sessionId,
            cancellationToken).ConfigureAwait(false);

        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            state.State = cancelled ? "cancelled" : "completed";
            state.UpdatedAt = DateTimeOffset.UtcNow;
            var snapshot = state.Snapshot();
            return snapshot;
        }
        finally
        {
            state.Gate.Release();
            state.Gate.Dispose();
        }
    }

    public async Task<SpeechResponse> SynthesizeAsync(
        SpeechRequest request,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        var session = await BeginSpeechSessionAsync(
            new SpeechSessionRequest(),
            cancellationToken).ConfigureAwait(false);
        var cancelled = false;
        try
        {
            var paragraph = await SynthesizeSpeechParagraphCoreAsync(
                session.SessionId,
                new SpeechParagraphRequest(request.Text, 0, request.Speed),
                transientPlayback: false,
                cancellationToken).ConfigureAwait(false);
            return new SpeechResponse(paragraph.Artifact, paragraph.Provider);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            try
            {
                _ = await EndSpeechSessionAsync(
                    session.SessionId,
                    cancelled,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _runtime.WriteLog("Warning", "speech.session.cleanup_failed", "Eine kurzlebige Vorlesesitzung konnte nicht vollständig bereinigt werden.");
            }
        }
    }

    private async Task<SpeechSynthesisOutcome> SynthesizeDeterministicallyAsync(
        SpeechSessionState state,
        SpeechParagraphRequest request,
        CancellationToken cancellationToken)
    {
        var parts = request.Parts is { Count: > 0 }
            ? request.Parts
            : [new SpeechParagraphPart(request.ParagraphIndex, request.Text)];
        var result = await SynthesizeProviderParagraphAsync(
            state,
            request,
            true,
            cancellationToken).ConfigureAwait(false);
        if (result.Timings is not { Count: > 0 }
            || result.Timings.Count != parts.Count
            || !result.Timings.Select(static timing => timing.SegmentIndex)
                .SequenceEqual(parts.Select(static part => part.SegmentIndex)))
        {
            DeleteWorkerArtifact(result.RelativePath);
            throw new InvalidDataException(
                "Die deterministische Satzsynthese lieferte keine vollständigen Zeitmarken.");
        }
        return new(
            result,
            result.Timings,
            SpeechAlignmentStatus.Deterministic,
            1.0);
    }

    private async Task<WorkerSpeechResult> SynthesizeProviderParagraphAsync(
        SpeechSessionState state,
        SpeechParagraphRequest request,
        bool forceSegmentSynthesis,
        CancellationToken cancellationToken)
    {
        await using var lease = await _scheduler.AcquireAsync(
            "text-to-speech",
            state.SessionId,
            GpuLeaseMode.Speech,
            cancellationToken).ConfigureAwait(false);
        return await _workers.SynthesizeParagraphAsync(
            state.SessionId,
            request,
            forceSegmentSynthesis,
            cancellationToken).ConfigureAwait(false);
    }

    private void DeleteWorkerArtifact(string relativePath)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(_options.ResolvedWorkerDataDirectory, normalized));
        var root = Path.GetFullPath(_options.WorkerArtifactDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public async Task<ProcessedMediaResult> InspectMediaAsync(
        WorkerMediaRequest request,
        string runId,
        CancellationToken cancellationToken = default) =>
        await InspectMediaAsync(request, runId, sourceFileName: null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Like <see cref="InspectMediaAsync(WorkerMediaRequest, string, CancellationToken)"/>; the exported original and its
    /// thumbnail are named after <paramref name="sourceFileName"/> (the uploaded file) instead of the worker's generic
    /// "original.png" / "thumbnail.jpg", so the chat, "Öffnen" and saving show the image's real name.
    /// The media worker needs no graphics card, so nothing waits here for a model turn or a drawing.
    /// </summary>
    public async Task<ProcessedMediaResult> InspectMediaAsync(
        WorkerMediaRequest request,
        string runId,
        string? sourceFileName,
        CancellationToken cancellationToken = default)
    {
        await _mediaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var activity = _serviceActivities?.Begin("media-analysis", runId);
            var result = await _workers.InspectMediaAsync(request, cancellationToken).ConfigureAwait(false);
            var artifacts = new List<ArtifactDescriptor>();
            ArtifactDescriptor? original = null;
            // Import the image original before its derivatives, so every
            // thumbnail has an explicit original reference in persisted metadata.
            foreach (var item in result.Artifacts.Concat(result.Frames)
                .OrderByDescending(static item => item.Role == "original"))
            {
                var metadata = new Dictionary<string, string>(item.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                metadata["visibility"] = "internal";
                metadata["sourceUploadId"] = request.UploadId;
                metadata["runId"] = runId;
                if (original is not null && item.Role != "original")
                {
                    metadata["originalArtifactId"] = original.ArtifactId;
                    metadata["originalSha256"] = original.Sha256;
                    metadata["originalFileName"] = original.FileName;
                    metadata["originalMediaType"] = original.MediaType;
                }
                if (!string.IsNullOrWhiteSpace(item.Role))
                {
                    metadata["role"] = item.Role;
                }

                if (!string.IsNullOrWhiteSpace(item.Group))
                {
                    metadata["group"] = item.Group;
                }

                if (item.TimecodeSeconds is { } timecode)
                {
                    metadata["timecodeSeconds"] = timecode.ToString(CultureInfo.InvariantCulture);
                }

                if (item.UntilSeconds is { } until) metadata["untilSeconds"] = until.ToString(CultureInfo.InvariantCulture);
                if (item.Times is { Count: > 0 } times)
                    metadata["times"] = string.Join(' ', times.Select(static time => time.ToString(CultureInfo.InvariantCulture)));

                var imported = await ImportAsync(
                    item.RelativePath,
                    SourceNamedFile(item.FileName, item.Role, sourceFileName),
                    item.MediaType,
                    metadata,
                    cancellationToken).ConfigureAwait(false);
                artifacts.Add(imported);
                if (item.Role == "original") original = imported;
            }

            return new ProcessedMediaResult(result.Kind, result.Metadata.Clone(), artifacts);
        }
        finally { _mediaGate.Release(); }
    }

    /// <summary>
    /// The original keeps the uploaded file's name (with the worker's extension, the bytes may be re-encoded), the
    /// thumbnail and the picture of a video get "-vorschau"; frames and other derivatives keep the worker's name.
    /// </summary>
    internal static string SourceNamedFile(string workerFileName, string? role, string? sourceFileName)
    {
        if (role is not ("original" or "thumbnail" or MediaFiles.PosterRole) || string.IsNullOrWhiteSpace(sourceFileName)) return workerFileName;
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(sourceFileName.Replace('\\', '/')).Trim());
        stem = new string([.. stem.Select(static character => Path.GetInvalidFileNameChars().Contains(character) || char.IsControl(character) ? '_' : character)]).Trim(' ', '.');
        if (stem.Length == 0) return workerFileName;
        if (stem.Length > 96) stem = stem[..96].TrimEnd(' ', '.');
        var extension = Path.GetExtension(workerFileName);
        return stem + (role == "original" ? "" : "-vorschau") + extension;
    }

    public async Task<string> PrepareLmModelAsync(
        string modelId,
        int contextLength,
        CancellationToken cancellationToken = default) =>
        (await PrepareLmModelWithStatusAsync(
            modelId,
            contextLength,
            loadingStarted: null,
            cancellationToken).ConfigureAwait(false)).InstanceId;

    internal async Task<ModelPreparation> PrepareLmModelWithStatusAsync(
        string modelId,
        int contextLength,
        Func<CancellationToken, Task>? loadingStarted,
        CancellationToken cancellationToken = default)
    {
        await _resourceTransitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var modelStatus = await _modelRuntime.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            var selected = ModelRuntimeClient.ResolveModelStatus(modelStatus.Models, modelId, "general")
                ?? ModelRuntimeClient.ResolveModelStatus(modelStatus.Models, modelId, "vision")
                ?? ModelRuntimeClient.ResolveModelStatus(modelStatus.Models, modelId, "embedding");
            if (selected is { Loaded: false })
            {
                // Heavy native llama targets replace optional worker allocations,
                // while the resident speech stack remains available.
                await _workers.ReleaseAllAsync(
                    exceptWorker: ResidentSpeechWorkerName,
                    cancellationToken).ConfigureAwait(false);
            }

            return await _modelRuntime.EnsureModelPreparedAsync(
                modelId,
                contextLength,
                loadingStarted,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _resourceTransitionGate.Release();
        }
    }

    private static async Task PrepareWorkerAsync(string workerName, CancellationToken cancellationToken)
    {
        _ = workerName switch
        {
            "speech" or "media" => workerName,
            _ => throw new ArgumentOutOfRangeException(nameof(workerName)),
        };
        // Worker preparation is intentionally independent of native llama. Media
        // and speech work must not cause an implicit General-AI transition.
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task TryReleaseWorkerAsync(string workerName, CancellationToken cancellationToken)
    {
        try
        {
            await _workers.ReleaseAsync(workerName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TaskCanceledException or IOException)
        {
            // An unavailable optional worker cannot hold GPU memory.
        }
    }

    private static double ReadMetadataDouble(
        IReadOnlyDictionary<string, string>? metadata,
        string key) =>
        metadata is not null
        && metadata.TryGetValue(key, out var value)
        && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static int ReadMetadataInt(
        IReadOnlyDictionary<string, string>? metadata,
        string key) =>
        metadata is not null
        && metadata.TryGetValue(key, out var value)
        && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    public void Dispose()
    {
        foreach (var session in _speechSessions.Values)
        {
            session.Gate.Dispose();
        }
        _speechSessions.Clear();
        _resourceTransitionGate.Dispose();
        _mediaGate.Dispose();
        _mediaSpeechGate.Dispose();
        _recognitionGate.Dispose();
    }

    private async Task<ArtifactDescriptor> ImportAsync(
        string relativePath,
        string fileName,
        string mediaType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        var normalizedRelative = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var source = Path.GetFullPath(Path.Combine(_options.ResolvedWorkerDataDirectory, normalizedRelative));
        var allowedRoot = Path.GetFullPath(_options.WorkerArtifactDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!source.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Worker artifact path escaped the configured data scope.");
        }

        var artifact = await _artifacts.ImportAsync(
            source,
            fileName,
            mediaType,
            metadata,
            cancellationToken).ConfigureAwait(false);
        try
        {
            File.Delete(source);
        }
        catch (IOException)
        {
            _runtime.WriteLog("Warning", "worker.artifact.cleanup_failed", "Worker-Zwischendatei konnte nicht entfernt werden.");
        }
        catch (UnauthorizedAccessException)
        {
            _runtime.WriteLog("Warning", "worker.artifact.cleanup_failed", "Worker-Zwischendatei konnte nicht entfernt werden.");
        }

        return artifact;
    }

    private sealed class SpeechSessionState
    {
        public SpeechSessionState(
            string sessionId,
            SpeechContentProfile profile,
            string provider,
            DateTimeOffset createdAt)
        {
            SessionId = sessionId;
            Profile = profile;
            Provider = provider;
            CreatedAt = createdAt;
            UpdatedAt = createdAt;
        }

        public string SessionId { get; }
        public SpeechContentProfile Profile { get; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string State { get; set; } = "active";
        public string Provider { get; }
        public bool GeneralModelEjected { get; set; }
        public DateTimeOffset CreatedAt { get; }
        public DateTimeOffset UpdatedAt { get; set; }

        public SpeechSessionSnapshot Snapshot() => new(
            SessionId,
            State,
            Profile,
            Provider,
            GeneralModelEjected,
            CreatedAt,
            UpdatedAt);
    }

    private sealed record SpeechSynthesisOutcome(
        WorkerSpeechResult Result,
        IReadOnlyList<SpeechParagraphTiming> Timings,
        SpeechAlignmentStatus AlignmentStatus,
        double? AlignmentConfidence);
}

public sealed record ProcessedMediaResult(
    string Kind,
    JsonElement Metadata,
    IReadOnlyList<ArtifactDescriptor> Artifacts);
